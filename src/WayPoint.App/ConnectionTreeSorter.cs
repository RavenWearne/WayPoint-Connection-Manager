using System.Collections.ObjectModel;

namespace WayPoint.App;

/// <summary>Builds and applies deterministic natural alphanumeric ordering for each sibling group.</summary>
internal static class ConnectionTreeSorter
{
    internal const int MaximumConnectionCount = SqlConnectionReader.MaximumConnectionCount;
    internal const int MaximumHierarchyDepth = SqlConnectionReader.MaximumHierarchyDepth;

    internal sealed record SiblingGroup(
        ConnectionNode? Parent,
        IList<ConnectionNode> Items,
        IReadOnlyList<ConnectionNode> CurrentOrder,
        IReadOnlyList<ConnectionNode> SortedOrder)
    {
        internal bool NeedsSorting => !CurrentOrder.SequenceEqual(SortedOrder);
    }

    internal sealed record SortPlan(IReadOnlyList<SiblingGroup> Groups, IReadOnlyList<ConnectionNode> Nodes)
    {
        internal bool NeedsSorting => Groups.Any(group => group.NeedsSorting);
    }

    private static readonly IComparer<string> AlphanumericComparer = new NaturalStringComparer();

    internal static SortPlan CreatePlan(IEnumerable<ConnectionNode> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var groups = new List<SiblingGroup>();
        var nodes = new List<ConnectionNode>();
        var identifiers = new HashSet<Guid>();
        var pending = new Stack<(ConnectionNode? Parent, IList<ConnectionNode> Items, int Depth)>();

        var rootItems = roots as IList<ConnectionNode> ?? roots.ToList();
        pending.Push((null, rootItems, 1));
        while (pending.TryPop(out var current))
        {
            if (current.Depth > MaximumHierarchyDepth)
                throw new InvalidDataException("The connection hierarchy exceeds the safe depth limit and cannot be sorted.");
            if (nodes.Count + current.Items.Count > MaximumConnectionCount)
                throw new InvalidDataException("The connection tree exceeds the supported item limit and cannot be sorted.");

            var snapshot = current.Items.ToArray();
            if (snapshot.Any(node => node is null))
                throw new InvalidDataException("The connection tree contains an empty item and cannot be sorted.");
            foreach (var node in snapshot)
            {
                if (node.Id == Guid.Empty || !identifiers.Add(node.Id))
                    throw new InvalidDataException("The connection tree contains an invalid or duplicate identifier and cannot be sorted safely.");
                nodes.Add(node);
            }

            var sorted = snapshot.OrderBy(node => node.Name, AlphanumericComparer).ToArray();
            groups.Add(new(current.Parent, current.Items, snapshot, Array.AsReadOnly(sorted)));
            foreach (var folder in snapshot.Reverse())
            {
                if (folder.Children.Count > 0 && !folder.IsFolder)
                    throw new InvalidDataException("A connection has child items without being a folder and cannot be sorted safely.");
                if (folder.IsFolder && folder.Children.Count > 0)
                    pending.Push((folder, folder.Children, current.Depth + 1));
            }
        }

        return new SortPlan(groups.AsReadOnly(), nodes.AsReadOnly());
    }

    internal static void ApplyGroupOrder(IList<ConnectionNode> items, IReadOnlyList<ConnectionNode> targetOrder)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(targetOrder);
        if (items.Count != targetOrder.Count) throw new InvalidOperationException("The sibling list changed while it was being sorted.");

        for (int targetIndex = 0; targetIndex < targetOrder.Count; targetIndex++)
        {
            var desired = targetOrder[targetIndex];
            if (ReferenceEquals(items[targetIndex], desired)) continue;
            int currentIndex = IndexOfReference(items, desired);
            if (currentIndex < targetIndex) throw new InvalidOperationException("The sibling list changed while it was being sorted.");

            if (items is ObservableCollection<ConnectionNode> observable)
            {
                observable.Move(currentIndex, targetIndex);
            }
            else
            {
                items.RemoveAt(currentIndex);
                items.Insert(targetIndex, desired);
            }
        }
    }

    private static int IndexOfReference(IList<ConnectionNode> items, ConnectionNode desired)
    {
        for (int index = 0; index < items.Count; index++)
            if (ReferenceEquals(items[index], desired)) return index;
        return -1;
    }

    private sealed class NaturalStringComparer : IComparer<string>
    {
        public int Compare(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;

            int leftIndex = 0;
            int rightIndex = 0;
            while (leftIndex < left.Length && rightIndex < right.Length)
            {
                bool leftDigit = char.IsAsciiDigit(left[leftIndex]);
                bool rightDigit = char.IsAsciiDigit(right[rightIndex]);
                if (leftDigit && rightDigit)
                {
                    int leftEnd = leftIndex;
                    while (leftEnd < left.Length && char.IsAsciiDigit(left[leftEnd])) leftEnd++;
                    int rightEnd = rightIndex;
                    while (rightEnd < right.Length && char.IsAsciiDigit(right[rightEnd])) rightEnd++;

                    int leftSignificant = leftIndex;
                    while (leftSignificant < leftEnd - 1 && left[leftSignificant] == '0') leftSignificant++;
                    int rightSignificant = rightIndex;
                    while (rightSignificant < rightEnd - 1 && right[rightSignificant] == '0') rightSignificant++;

                    int digitLengthComparison = (leftEnd - leftSignificant).CompareTo(rightEnd - rightSignificant);
                    if (digitLengthComparison != 0) return digitLengthComparison;
                    int digitComparison = string.Compare(left, leftSignificant, right, rightSignificant,
                        leftEnd - leftSignificant, StringComparison.Ordinal);
                    if (digitComparison != 0) return digitComparison;

                    int leadingZeroComparison = (leftSignificant - leftIndex).CompareTo(rightSignificant - rightIndex);
                    if (leadingZeroComparison != 0) return leadingZeroComparison;
                    leftIndex = leftEnd;
                    rightIndex = rightEnd;
                    continue;
                }

                char leftCharacter = char.ToUpperInvariant(left[leftIndex]);
                char rightCharacter = char.ToUpperInvariant(right[rightIndex]);
                int characterComparison = leftCharacter.CompareTo(rightCharacter);
                if (characterComparison != 0) return characterComparison;
                leftIndex++;
                rightIndex++;
            }

            int lengthComparison = (left.Length - leftIndex).CompareTo(right.Length - rightIndex);
            if (lengthComparison != 0) return lengthComparison;
            int ignoreCaseComparison = StringComparer.OrdinalIgnoreCase.Compare(left, right);
            return ignoreCaseComparison != 0 ? ignoreCaseComparison : StringComparer.Ordinal.Compare(left, right);
        }
    }
}
