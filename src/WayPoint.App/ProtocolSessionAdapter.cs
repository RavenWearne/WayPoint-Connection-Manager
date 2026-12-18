using System.Windows;
using System.Windows.Threading;

namespace WayPoint.App;

/// <summary>Bridges protocol transport events and commands into workspace session state.</summary>
internal sealed class ProtocolSessionAdapter(SessionWorkspaceState workspace)
{
    private readonly SessionWorkspaceState workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    private readonly Dictionary<ConnectionSession, Action> unbindActions = new(ReferenceEqualityComparer.Instance);

    public void BindSsh(ConnectionSession session, SshSession transport)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(transport);
        var terminal = session.SshTerminalSession ?? throw new InvalidOperationException("The SSH terminal was not initialized.");
        var pump = Application.Current is { } application ? new TerminalOutputPump(terminal.FeedOutput, application.Dispatcher) : null;
        Action<string> output = text => { if (pump is null) Dispatch(() => terminal.FeedOutput(text)); else pump.Append(text); };
        Action disconnected = () => Dispatch(() =>
        {
            if (!workspace.Sessions.Contains(session)) return;
            pump?.Dispose();
            terminal.MarkDisconnected();
            session.RefreshSshState();
        });
        BindTransport(session, pump,
            () => { transport.Disconnected += disconnected; transport.OutputReceived += output; },
            () => { transport.OutputReceived -= output; transport.Disconnected -= disconnected; });
        if (!transport.IsConnected)
        {
            terminal.MarkDisconnected();
            session.RefreshSshState();
        }
    }

    public void BindTelnet(ConnectionSession session, TelnetSession transport)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(transport);
        var pump = Application.Current is { } application ? new TerminalOutputPump(session.AppendTerminalOutput, application.Dispatcher) : null;
        Action<string> output = text => { if (pump is null) Dispatch(() => session.AppendTerminalOutput(text)); else pump.Append(text); };
        Action disconnected = () => Dispatch(() =>
        {
            if (!workspace.Sessions.Contains(session)) return;
            pump?.Dispose();
            session.AppendTerminalOutput("\r\n[Telnet connection closed]\r\n");
            session.RefreshTelnetState();
        });
        BindTransport(session, pump,
            () => { transport.Disconnected += disconnected; transport.OutputReceived += output; },
            () => { transport.OutputReceived -= output; transport.Disconnected -= disconnected; });
        if (!transport.IsConnected)
        {
            session.AppendTerminalOutput("\r\n[Telnet connection closed]\r\n");
            session.RefreshTelnetState();
        }
    }

    public void BindVnc(ConnectionSession session, VncSession transport)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(transport);
        Action disconnected = () => Dispatch(() =>
        {
            if (workspace.Sessions.Contains(session)) session.RefreshVncState();
        });
        BindTransport(session, null,
            () => transport.Disconnected += disconnected,
            () => transport.Disconnected -= disconnected);
        if (!transport.IsConnected) session.RefreshVncState();
    }

    public Task SendTerminalInputAsync(ConnectionSession session, string input)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(input);
        if (session.LiveSshSession is { IsConnected: true } ssh) return ssh.SendAsync(input + "\r");
        if (session.LiveTelnetSession is { IsConnected: true } telnet) return telnet.SendLineAsync(input);
        return Task.CompletedTask;
    }

    public void Unbind(ConnectionSession session)
    {
        if (!unbindActions.Remove(session, out var unbind)) return;
        unbind();
    }

    private void BindTransport(ConnectionSession session, TerminalOutputPump? pump, Action subscribe, Action unsubscribe)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (unbindActions.ContainsKey(session))
        {
            pump?.Dispose();
            throw new InvalidOperationException("The protocol session is already bound to a transport.");
        }
        unbindActions.Add(session, () =>
        {
            try { unsubscribe(); }
            finally { pump?.Dispose(); }
        });
        try { subscribe(); }
        catch
        {
            try { Unbind(session); }
            catch (Exception ex) { DiagnosticLog.Write("Failed partial protocol event cleanup", ex); }
            throw;
        }
    }

    private static void Dispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }
        if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            _ = dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
    }
}
