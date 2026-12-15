namespace WayPoint.App;

/// <summary>Builds the hierarchical tree view shown for a connection search.</summary>
internal static class ConnectionTreeProjection
{
    /// <summary>
    /// Immutable search input captured on the UI thread before filtering is moved
    /// to a worker thread. It deliberately contains no references to mutable
    /// ConnectionNode objects.
    /// </summary>
    internal sealed record SearchNodeSnapshot(
        Guid Id,
        string Name,
        string Protocol,
        string Host,
        string Username,
        string Notes,
        int? Port,
        string? PortText,
        bool IsFavorite,
        bool IsFolder,
        IReadOnlyList<SearchNodeSnapshot> Children);

    internal sealed record SearchResult(
        IReadOnlyList<ConnectionNode> Roots,
        Dictionary<Guid, ConnectionNode> ProjectedFolders,
        Guid? SelectedId);

    internal sealed record SearchInput(
        IReadOnlyList<SearchNodeSnapshot> Snapshot,
        IReadOnlyDictionary<Guid, ConnectionNode> LiveNodes);

    public static IReadOnlyList<ConnectionNode> Search(IEnumerable<ConnectionNode> roots, string? query)
        => Search(roots, query, "All", [], null, CancellationToken.None).Roots;

    internal static IReadOnlyList<SearchNodeSnapshot> CaptureSnapshot(IEnumerable<ConnectionNode> roots)
        => CaptureSearchInput(roots).Snapshot;

    internal static SearchInput CaptureSearchInput(IEnumerable<ConnectionNode> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var liveNodes = new Dictionary<Guid, ConnectionNode>();
        SearchNodeSnapshot[] snapshot = roots.Select(node => CaptureNode(node, liveNodes)).ToArray();
        return new SearchInput(Array.AsReadOnly(snapshot), liveNodes);
    }

    private static SearchNodeSnapshot CaptureNode(ConnectionNode node, IDictionary<Guid, ConnectionNode> liveNodes)
    {
        liveNodes.TryAdd(node.Id, node);
        SearchNodeSnapshot[] children = node.Children.Select(child => CaptureNode(child, liveNodes)).ToArray();
        return new SearchNodeSnapshot(
            node.Id,
            node.Name,
            node.Protocol,
            node.Host,
            node.Username,
            node.Notes,
            node.Port,
            node.Port?.ToString(),
            node.IsFavorite,
            node.IsFolder,
            Array.AsReadOnly(children));
    }

    internal static SearchResult Search(
        IEnumerable<ConnectionNode> roots,
        string? query,
        string treeMode,
        IReadOnlyList<Guid> recentIds,
        Guid? selectedId,
        CancellationToken cancellationToken)
    {
        var input = CaptureSearchInput(roots);
        var result = Search(input.Snapshot, query, treeMode, recentIds, selectedId, cancellationToken);
        return BindToLiveNodes(result, input.LiveNodes);
    }

    internal static SearchResult Search(
        IReadOnlyList<SearchNodeSnapshot> roots,
        string? query,
        string treeMode,
        IReadOnlyList<Guid> recentIds,
        Guid? selectedId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roots);
        string[] terms = (query ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        IEnumerable<SearchNodeSnapshot> source = SelectSource(roots, treeMode, recentIds, cancellationToken);
        if (terms.Length == 0)
            return new SearchResult(source.Select(CreateMatchNode).ToArray(), new Dictionary<Guid, ConnectionNode>(), selectedId);

        var result = new List<ConnectionNode>();
        var projectedFolders = new Dictionary<Guid, ConnectionNode>();
        foreach (var root in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = Filter(root, terms, selectedId, projectedFolders, cancellationToken);
            if (match is not null) result.Add(match);
        }
        return new SearchResult(result, projectedFolders, selectedId);
    }

    /// <summary>
    /// Resolves detached search-result markers against the live tree. Call only
    /// on the owning UI thread after background filtering has finished.
    /// </summary>
    internal static SearchResult BindToLiveNodes(SearchResult result, IReadOnlyDictionary<Guid, ConnectionNode> liveNodes)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(liveNodes);

        var reboundFolders = new Dictionary<Guid, ConnectionNode>();
        ConnectionNode Resolve(ConnectionNode node)
        {
            if (result.ProjectedFolders.TryGetValue(node.Id, out var projection) && ReferenceEquals(projection, node))
            {
                var children = node.Children.Select(Resolve).ToArray();
                node.Children.Clear();
                foreach (var child in children) node.Children.Add(child);
                reboundFolders[node.Id] = node;
                return node;
            }
            return liveNodes.TryGetValue(node.Id, out var liveNode) ? liveNode : node;
        }

        var roots = result.Roots.Select(Resolve).ToArray();
        return result with { Roots = roots, ProjectedFolders = reboundFolders };
    }

    private static IEnumerable<SearchNodeSnapshot> SelectSource(
        IReadOnlyList<SearchNodeSnapshot> roots,
        string treeMode,
        IReadOnlyList<Guid> recentIds,
        CancellationToken cancellationToken)
    {
        if (treeMode == "Favorites")
        {
            foreach (var node in Flatten(roots, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node.IsFavorite) yield return node;
            }
            yield break;
        }

        if (treeMode == "Recent")
        {
            var byId = new Dictionary<Guid, SearchNodeSnapshot>();
            foreach (var node in Flatten(roots, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                byId.TryAdd(node.Id, node);
            }
            foreach (Guid id in recentIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (byId.TryGetValue(id, out var node)) yield return node;
            }
            yield break;
        }

        foreach (var node in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return node;
        }
    }

    private static IEnumerable<SearchNodeSnapshot> Flatten(IReadOnlyList<SearchNodeSnapshot> roots, CancellationToken cancellationToken)
    {
        var stack = new Stack<IEnumerator<SearchNodeSnapshot>>();
        stack.Push(roots.GetEnumerator());
        try
        {
            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = stack.Peek();
                if (!current.MoveNext())
                {
                    current.Dispose();
                    stack.Pop();
                    continue;
                }

                var node = current.Current;
                yield return node;
                if (node.Children.Count > 0) stack.Push(node.Children.GetEnumerator());
            }
        }
        finally
        {
            while (stack.TryPop(out var enumerator)) enumerator.Dispose();
        }
    }

    private static ConnectionNode? Filter(
        SearchNodeSnapshot node,
        IReadOnlyList<string> terms,
        Guid? selectedId,
        Dictionary<Guid, ConnectionNode> projectedFolders,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Matches(node, terms)) return CreateMatchNode(node);

        var children = new List<ConnectionNode>();
        foreach (var child in node.Children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = Filter(child, terms, selectedId, projectedFolders, cancellationToken);
            if (match is not null) children.Add(match);
        }
        if (children.Count == 0) return null;

        // Keep a lightweight folder projection only for ancestors of matches.
        // The stable ID lets the view resolve selection and commands against the
        // original node in the workspace rather than mutating the saved tree.
        var projection = new ConnectionNode
        {
            Id = node.Id,
            Name = node.Name,
            Protocol = node.Protocol,
            Host = node.Host,
            Port = node.Port,
            Username = node.Username,
            IsFavorite = node.IsFavorite,
            IsExpanded = true,
            IsSelected = node.Id == selectedId,
            Children = new(children)
        };
        projectedFolders[node.Id] = projection;
        return projection;
    }

    private static bool Matches(SearchNodeSnapshot node, IReadOnlyList<string> terms)
    {
        string searchable = string.Join('\n', node.Name, node.Host, node.Protocol, node.Username, node.Notes, node.PortText);
        return terms.All(term => searchable.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static ConnectionNode CreateMatchNode(SearchNodeSnapshot node) => new()
    {
        Id = node.Id,
        Name = node.Name,
        Protocol = node.Protocol,
        Host = node.Host,
        Port = node.Port,
        Username = node.Username,
        IsFavorite = node.IsFavorite,
        IsSelected = false
    };
}
