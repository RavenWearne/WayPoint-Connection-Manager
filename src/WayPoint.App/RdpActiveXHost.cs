using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Diagnostics;

namespace WayPoint.App;

/// <summary>Windows native Remote Desktop ActiveX client, hosted by WindowsFormsHost in WPF.</summary>
public sealed class RdpActiveXHost : AxHost
{
    private static readonly Guid ClientClsid = new("8B918B82-7985-4C24-89DF-C33AD2BBFBCD");
    private static readonly RdpTeardownCoordinator teardownCoordinator = new();
    private dynamic? client;
    private MSTSCLib.IMsRdpClient9? resizeClient;
    private MSTSCLib.IMsTscAxEvents_Event? rdpEvents;
    private RdpEventSubscriptionSet? rdpEventSubscriptions;
    private MSTSCLib.IMsTscAxEvents_OnDisconnectedEventHandler? disconnectedHandler;
    private MSTSCLib.IMsTscAxEvents_OnConfirmCloseEventHandler? confirmCloseHandler;
    private readonly System.Windows.Forms.Timer resizeTimer;
    private readonly System.Windows.Forms.Timer disconnectPollTimer;
    private System.Threading.Timer? teardownWatchdog;
    private int lastDisplayWidth;
    private int lastDisplayHeight;
    private bool resizeFailureLogged;
    private bool disconnectPollFailureLogged;
    private int disconnectPollInProgress;
    private int disconnectRequestInProgress;
    private int lastLoggedDisconnectState = int.MinValue;
    private int longTeardownLogged;
    private bool autoResizeEnabled;
    private bool nativeFullScreen;
    private bool containerFullScreenActive;
    private MSTSCLib.IMsTscAxEvents_OnConnectedEventHandler? nativeFullScreenConnected;
    private MSTSCLib.IMsTscAxEvents_OnRequestGoFullScreenEventHandler? requestNativeFullScreen;
    private MSTSCLib.IMsTscAxEvents_OnRequestLeaveFullScreenEventHandler? requestNativeWindowed;
    private MSTSCLib.IMsTscAxEvents_OnRequestContainerMinimizeEventHandler? requestContainerMinimize;
    public event Action<bool>? NativeFullScreenRequested;
    public event EventHandler? NativeMinimizeRequested;
    public event EventHandler? NativeFullScreenFailed;
    private bool baseDisposed;
    private bool disposalDeferred;
    private bool disposalQueued;
    private bool safeToDispose;
    private long teardownStarted;
    private RdpDisconnectLifecycle closeLifecycle = new();
    private RdpTeardownCoordinator.TeardownLease? teardownLease;
    private readonly object teardownLeaseSync = new();
    private Guid associatedConnectionId;

    public event EventHandler? TransportDisconnected;
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Action? BeforeRetirement { get; set; }

    /// <summary>Waits until a prior ActiveX transport is confirmed disconnected.</summary>
    internal static Task WaitForPendingTeardownsAsync(Guid connectionId) => teardownCoordinator.WaitForPendingAsync(connectionId);
    /// <summary>Waits until every closing ActiveX control has been fully retired.</summary>
    internal static Task WaitForAllPendingTeardownsAsync() => teardownCoordinator.WaitForAllPendingAsync();
    internal static bool HasPendingTeardowns() => teardownCoordinator.HasAnyPending();
    internal static Task<T?> CreateAfterPendingTeardownsAsync<T>(Guid connectionId, Func<bool> shouldCreate, Func<T> factory) where T : class
        => teardownCoordinator.CreateAfterPendingAsync(connectionId, shouldCreate, factory);
    internal static Task<RdpActiveXHost?> CreateAfterPendingTeardownsAsync(Guid connectionId, Func<bool> shouldCreate)
        // mRemoteNG creates a new ActiveX client after disconnect. Although the
        // Remote Desktop control exposes Connect() again, reusing a disconnected
        // COM object can leave it in a stale state and destabilize quick reconnects.
        // Start a fresh client once Windows confirms the previous transport ended;
        // local COM retirement can finish independently afterward.
        => teardownCoordinator.CreateAfterPendingAsync(connectionId, shouldCreate, () => new RdpActiveXHost());
    internal static bool HasPendingTeardowns(Guid connectionId) => teardownCoordinator.HasPending(connectionId);
    internal void AssociateConnection(Guid connectionId)
    {
        if (connectionId == Guid.Empty) throw new ArgumentException("An RDP connection identifier is required.", nameof(connectionId));
        if (associatedConnectionId != Guid.Empty && associatedConnectionId != connectionId)
            throw new InvalidOperationException("An RDP ActiveX control cannot be reused for another connection.");
        associatedConnectionId = connectionId;
    }
    internal void SetAutoResizeEnabled(bool enabled)
    {
        if (nativeFullScreen) enabled = false;
        if (autoResizeEnabled == enabled) return;
        autoResizeEnabled = enabled;
        if (enabled && resizeClient is not null) QueueAutoResize();
    }
    public RdpActiveXHost() : base(ClientClsid.ToString("B"))
    {
        Dock = DockStyle.Fill;
        resizeTimer = new System.Windows.Forms.Timer { Interval = 350 };
        resizeTimer.Tick += (_, _) => { resizeTimer.Stop(); ApplyAutoResize(); };
        disconnectPollTimer = new System.Windows.Forms.Timer { Interval = RdpDisconnectPollingPolicy.PollIntervalMilliseconds };
        disconnectPollTimer.Tick += DisconnectPollTimer_Tick;
        Resize += (_, _) =>
        {
            if (autoResizeEnabled) QueueAutoResize();
        };
    }
    private void QueueAutoResize()
    {
        resizeTimer.Stop();
        resizeTimer.Start();
    }
    public void InitializeControl()
    {
        try
        {
            // A control is initialized once and fully disposed after disconnect.
            // Avoid duplicate event subscriptions if setup is called repeatedly.
            if (client is not null && !baseDisposed) return;
            if (Parent is null) throw new InvalidOperationException("The Remote Desktop control is not attached to its Windows Forms host.");
            if (!IsHandleCreated) CreateControl();
            _ = Handle;
            client = GetOcx();
            if (client is null) throw new InvalidOperationException("Windows did not create the Remote Desktop ActiveX instance.");
            resizeClient = client as MSTSCLib.IMsRdpClient9;
            if (resizeClient is null) throw new InvalidOperationException("Windows did not expose the Remote Desktop display-resize interface.");
            rdpEvents = client as MSTSCLib.IMsTscAxEvents_Event;
            if (rdpEvents is not null)
            {
                var events = rdpEvents;
                var disconnected = new MSTSCLib.IMsTscAxEvents_OnDisconnectedEventHandler(OnRdpDisconnected);
                var confirmClose = new MSTSCLib.IMsTscAxEvents_OnConfirmCloseEventHandler(OnRdpConfirmClose);
                disconnectedHandler = disconnected;
                confirmCloseHandler = confirmClose;
                try
                {
                    rdpEventSubscriptions = RdpEventSubscriptionSet.Attach(
                        () => events.OnDisconnected += disconnected,
                        () => events.OnDisconnected -= disconnected,
                        () => events.OnConfirmClose += confirmClose,
                        () => events.OnConfirmClose -= confirmClose,
                        ReportCleanupFailure);
                }
                catch (COMException eventError)
                {
                    rdpEvents = null;
                    DiagnosticLog.Write("RDP control disconnect events could not be subscribed", eventError);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException($"Windows Remote Desktop ActiveX initialization failed (HRESULT 0x{ex.HResult:X8}).", ex);
        }
    }
    public void ConnectTo(string host, string username, string password, int port = 3389, RdpConnectionOptions? options = null, string? gatewayPassword = null, bool nativeFullScreen = false)
    {
        this.nativeFullScreen = nativeFullScreen;
        if (nativeFullScreen) { autoResizeEnabled = false; resizeTimer.Stop(); }
        ConfigureConnection(host, username, password, port, options, gatewayPassword);
        if (nativeFullScreen) ConfigureNativeFullScreen();
        try { ((dynamic)client!).Connect(); }
        catch (Exception ex) { throw new InvalidOperationException($"Remote Desktop failed while starting the remote session (HRESULT 0x{ex.HResult:X8}).", ex); }
    }
    internal void ConfigureNativeFullScreen()
    {
            nativeFullScreen = true;
            autoResizeEnabled = false;
            resizeTimer.Stop();
            // The control negotiates monitor topology. The container handles
            // fullscreen so its host can cover every physical display.
            var nonScriptable = (MSTSCLib.IMsRdpClientNonScriptable3)client!;
            nonScriptable.ConnectionBarText = "WayPoint Connection Manager";
            dynamic rdp = client!;
            rdp.AdvancedSettings.ContainerHandledFullScreen = 1;
            rdp.AdvancedSettings2.DisplayConnectionBar = true;
            var events = rdpEvents ?? throw new InvalidOperationException("The RDP control's fullscreen connection events are unavailable.");
            if (nativeFullScreenConnected is null)
            {
                nativeFullScreenConnected = () =>
                {
                    // FullScreen is a connected-state property. Queue the change
                    // outside the COM callback once the transport is established.
                    BeginInvoke(new Action(() =>
                    {
                        if (baseDisposed || disposalDeferred || client is null) return;
                        try
                        {
                            if (((MSTSCLib.IMsRdpClient)client).Connected == 1)
                            {
                                containerFullScreenActive = true;
                                NativeFullScreenRequested?.Invoke(true);
                            }
                        }
                        catch (Exception ex)
                        {
                            DiagnosticLog.Write("Native RDP fullscreen could not be entered", ex);
                            NativeFullScreenFailed?.Invoke(this, EventArgs.Empty);
                        }
                    }));
                };
                events.OnConnected += nativeFullScreenConnected;
                requestNativeFullScreen = () =>
                {
                    // The host owns fullscreen. Do not ask ActiveX to create its
                    // own primary-monitor fullscreen window over the spanning host.
                    containerFullScreenActive = true;
                    NativeFullScreenRequested?.Invoke(containerFullScreenActive);
                };
                requestNativeWindowed = () =>
                {
                    containerFullScreenActive = false;
                    NativeFullScreenRequested?.Invoke(false);
                };
                requestContainerMinimize = () =>
                {
                    containerFullScreenActive = false;
                    NativeFullScreenRequested?.Invoke(false);
                    NativeMinimizeRequested?.Invoke(this, EventArgs.Empty);
                };
                events.OnRequestGoFullScreen += requestNativeFullScreen;
                events.OnRequestLeaveFullScreen += requestNativeWindowed;
                events.OnRequestContainerMinimize += requestContainerMinimize;
            }
    }

    internal void EnterNativeFullScreen()
    {
        if (!nativeFullScreen || baseDisposed || client is null) return;
        try
        {
            var rdp = (MSTSCLib.IMsRdpClient)client;
            if (rdp.Connected != 1) return;
            rdp.FullScreen = true;
            // Some client versions raise OnRequestGoFullScreen for this property
            // change and some simply update the property. Ensure the container
            // spans the local displays in either case.
            if (!containerFullScreenActive)
            {
                containerFullScreenActive = true;
                NativeFullScreenRequested?.Invoke(true);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Native RDP fullscreen could not be restored", ex);
            NativeFullScreenFailed?.Invoke(this, EventArgs.Empty);
            throw;
        }
    }

    public void ConfigureConnection(string host, string username, string password, int port = 3389, RdpConnectionOptions? options = null, string? gatewayPassword = null)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("An RDP host is required.");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "The RDP port must be between 1 and 65535.");
        var profile = options ?? new RdpConnectionOptions();
        if (!profile.IsValid()) throw new ArgumentException("The RDP profile contains invalid settings.", nameof(options));
        string stage = "initializing the Windows control";
        try
        {
            InitializeControl();
            dynamic rdp = client ?? throw new InvalidOperationException("The Windows Remote Desktop ActiveX instance is unavailable.");
            var nonScriptable3 = client as MSTSCLib.IMsRdpClientNonScriptable3
                ?? throw new InvalidOperationException("The Windows Remote Desktop control does not expose its credential settings interface.");
            var nonScriptable5 = client as MSTSCLib.IMsRdpClientNonScriptable5
                ?? throw new InvalidOperationException("The Windows Remote Desktop control does not expose its secure prompting interface.");
            stage = "setting the server and sign-in options";
            rdp.Server = host;
            rdp.UserName = username;
            bool separateGatewayPasswordPrompt = (profile.GatewayUsage is RdpGatewayUsageMethod.Always or RdpGatewayUsageMethod.Detect) &&
                profile.GatewayAuthentication == RdpGatewayAuthentication.Password && !profile.UseConnectionCredentials && string.IsNullOrEmpty(gatewayPassword);
            nonScriptable3.PromptForCredentials = string.IsNullOrEmpty(password);
            nonScriptable5.AllowPromptingForCredentials = string.IsNullOrEmpty(password) || separateGatewayPasswordPrompt;
            nonScriptable5.AllowCredentialSaving = false;
            rdp.Domain = profile.Domain;
            stage = "setting the display and device options";
            rdp.AdvancedSettings9.RDPPort = port;
            rdp.AdvancedSettings9.EnableCredSspSupport = profile.EnableNetworkLevelAuthentication;
            // Use the same explicit server authentication policy as the .rdp launcher.
            rdp.AdvancedSettings4.AuthenticationLevel = (int)profile.ServerAuthenticationLevel;
            var initialSize = autoResizeEnabled ? GetDisplaySize() : (0, 0);
            int initialWidth = initialSize.Item1 > 0 ? initialSize.Item1 : profile.DesktopWidth;
            int initialHeight = initialSize.Item2 > 0 ? initialSize.Item2 : profile.DesktopHeight;
            if (initialWidth > 0) rdp.DesktopWidth = initialWidth;
            if (initialHeight > 0) rdp.DesktopHeight = initialHeight;
            rdp.AdvancedSettings2.SmartSizing = profile.SmartSizing;
            rdp.ColorDepth = profile.ColorDepth;
            rdp.AdvancedSettings9.RedirectClipboard = profile.RedirectClipboard;
            rdp.AdvancedSettings9.RedirectDrives = profile.RedirectDrives;
            rdp.AdvancedSettings9.RedirectPrinters = profile.RedirectPrinters;
            nonScriptable5.UseMultimon = profile.UseMultipleMonitors;
            rdp.SecuredSettings.AudioRedirectionMode = (int)profile.AudioRedirection;
            rdp.AdvancedSettings8.AudioCaptureRedirectionMode = profile.RedirectMicrophone;
            stage = "setting the gateway options";
            if (profile.GatewayUsage == RdpGatewayUsageMethod.Default)
            {
                rdp.TransportSettings.GatewayProfileUsageMethod = 0;
                rdp.TransportSettings.GatewayUsageMethod = (int)profile.GatewayUsage;
            }
            else
            {
                rdp.TransportSettings.GatewayProfileUsageMethod = 1;
                rdp.TransportSettings.GatewayUsageMethod = (int)profile.GatewayUsage;
                if (profile.GatewayUsage is RdpGatewayUsageMethod.Always or RdpGatewayUsageMethod.Detect)
                {
                    rdp.TransportSettings.GatewayHostname = profile.GatewayHost;
                    rdp.TransportSettings.GatewayCredsSource = (int)profile.GatewayAuthentication;
                    rdp.TransportSettings.GatewayUserSelectedCredsSource = profile.GatewayAuthentication == RdpGatewayAuthentication.Any
                        ? (int)RdpGatewayAuthentication.Password
                        : (int)profile.GatewayAuthentication;
                    if (profile.GatewayAuthentication == RdpGatewayAuthentication.Password)
                    {
                        rdp.TransportSettings2.GatewayDomain = profile.UseConnectionCredentials || string.IsNullOrWhiteSpace(profile.GatewayDomain) ? profile.Domain : profile.GatewayDomain;
                        rdp.TransportSettings2.GatewayUsername = profile.UseConnectionCredentials || string.IsNullOrWhiteSpace(profile.GatewayUsername) ? username : profile.GatewayUsername;
                        rdp.TransportSettings2.GatewayPassword = profile.UseConnectionCredentials ? password : gatewayPassword ?? string.Empty;
                    }
                }
            }
            rdp.AdvancedSettings9.ClearTextPassword = password;
        }
        catch (Exception ex) when (ex is not InvalidOperationException || !ex.Message.StartsWith("Windows Remote Desktop ActiveX initialization failed", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Remote Desktop failed while {stage} (HRESULT 0x{ex.HResult:X8}).", ex);
        }
    }
    private (int Width, int Height) GetDisplaySize()
    {
        int width = ClientSize.Width;
        int height = ClientSize.Height;
        if (width < 200 || height < 200) return (0, 0);
        width = Math.Clamp(width, 200, 8192) & ~1;
        height = Math.Clamp(height, 200, 8192) & ~1;
        return (width, height);
    }
    private void ApplyAutoResize()
    {
        var client = resizeClient;
        if (!autoResizeEnabled || client is null) return;
        var (width, height) = GetDisplaySize();
        if (width == 0 || height == 0 || (width == lastDisplayWidth && height == lastDisplayHeight)) return;
        bool displayUpdateStarted = false;
        try
        {
            // Connected and UpdateSessionDisplaySettings both cross into the
            // ActiveX COM server. A teardown can invalidate the client between
            // resize events, so guard the state query as well as the update.
            if (client.Connected != 1) return;
            displayUpdateStarted = true;
            client.UpdateSessionDisplaySettings((uint)width, (uint)height, (uint)width, (uint)height, 0, 100, 100);
            lastDisplayWidth = width;
            lastDisplayHeight = height;
        }
        catch (COMException) when (displayUpdateStarted)
        {
            try
            {
                client.Reconnect((uint)width, (uint)height);
                lastDisplayWidth = width;
                lastDisplayHeight = height;
            }
            catch (Exception reconnectError)
            {
                if (!resizeFailureLogged)
                {
                    resizeFailureLogged = true;
                    DiagnosticLog.Write("RDP automatic resize failed", reconnectError);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or ObjectDisposedException)
        {
            if (!resizeFailureLogged)
            {
                resizeFailureLogged = true;
                DiagnosticLog.Write("RDP automatic resize failed", ex);
            }
        }
    }
    public void DeferDisposeUntilTabCloses(Guid connectionId)
    {
        if (baseDisposed || !closeLifecycle.TryBeginClose()) return;
        AssociateConnection(connectionId);
        disposalDeferred = true;
        teardownStarted = Stopwatch.GetTimestamp();
        teardownWatchdog = new System.Threading.Timer(
            _ => LogLongPendingTeardown(), null,
            TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        // Register before queuing the native disconnect. Reconnect actions can
        // start in the same dispatcher turn as tab removal, before Windows has
        // raised OnDisconnected; without this early lease they could create a
        // second ActiveX control while the previous transport is still live.
        EnsureTeardownLease();
        resizeTimer.Stop();
        // The RDP COM close request can synchronously wait on transport teardown. Queue
        // disconnect after the tab is removed so the WPF dispatcher stays responsive.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            // Let WPF paint the removed tab before entering the native ActiveX call.
            // Normal priority runs ahead of rendering and made the closed session
            // appear to remain on screen while COM was disconnecting.
            dispatcher.BeginInvoke(new Action(QueueNativeDisconnect), System.Windows.Threading.DispatcherPriority.Background);
            return;
        }
        QueueNativeDisconnect();
    }

    private void QueueNativeDisconnect()
    {
        if (baseDisposed) return;
        _ = RequestNativeDisconnectAsync();
    }

    private async Task RequestNativeDisconnectAsync()
    {
        if (baseDisposed) return;
        Interlocked.Exchange(ref disconnectRequestInProgress, 1);
        long started = Stopwatch.GetTimestamp();
        try
        {
            var disconnectRequest = client is null
                ? Task.FromResult(new RdpDisconnectRequestResult(true, null))
                : RdpDisconnectRequestRunner.RequestAsync(() => ((MSTSCLib.IMsRdpClient)client).Disconnect());
            // Use OnDisconnected as the primary state signal instead of making an
            // extra synchronous Connected COM call before Disconnect(). If events
            // are unavailable, fallback polling begins after the request unwinds.
            // Disconnect() may return before the server transport is fully gone.
            // Keep the old host parked and the per-connection gate held until
            // OnDisconnected (or Connected == 0) confirms that it has stopped.
            var result = await disconnectRequest;
            LogSlowNativeOperation("RDP native disconnect request", started);
            CompleteNativeDisconnectRequest(result.AlreadyDisconnected, result.Failure);
        }
        catch (Exception ex)
        {
            // A request task failure also completes the request side of the
            // lifecycle. Retire only if the disconnect event already arrived;
            // otherwise poll after the request unwinds and keep the handoff held.
            if (!baseDisposed)
            {
                if (closeLifecycle.CompleteCloseRequest(controlCanCloseImmediately: false))
                {
                    safeToDispose = true;
                    ScheduleControlRetirement();
                }
                else
                {
                    StartDisconnectPolling();
                }
            }
            DiagnosticLog.Write("RDP disconnect request failed", ex);
        }
        finally
        {
            Interlocked.Exchange(ref disconnectRequestInProgress, 0);
            if (safeToDispose) ScheduleControlRetirement();
        }
    }

    private void CompleteNativeDisconnectRequest(bool alreadyDisconnected, Exception? failure)
    {
        if (baseDisposed) return;
        if (failure is not null)
        {
            if (closeLifecycle.CompleteCloseRequest(controlCanCloseImmediately: false))
            {
                safeToDispose = true;
                ScheduleControlRetirement();
                DiagnosticLog.Write("RDP disconnect request failed after disconnect completion", failure);
                return;
            }

            StartDisconnectPolling();
            DiagnosticLog.Write("RDP control remains alive while disconnect completion is pending", failure);
            return;
        }

        if (closeLifecycle.CompleteCloseRequest(controlCanCloseImmediately: alreadyDisconnected))
        {
            safeToDispose = true;
            // Do not release the same-connection lease here. The transport is
            // gone, but creating a second ActiveX client while this one is still
            // attached, subscribed, or being disposed can destabilize rapid
            // reconnects. Dispose(bool) releases the lease after native retirement.
            ScheduleControlRetirement();
            return;
        }

        // Disconnect() returning means only that Windows accepted the request.
        // Keep the per-connection handoff until OnDisconnected or Connected == 0
        // confirms the transport is gone. Creating a replacement ActiveX control
        // before that point can race the old transport and fail on quick reconnect.
        StartDisconnectPolling();
    }

    private void StartDisconnectPolling()
    {
        if (baseDisposed || !disposalDeferred) return;
        if (rdpEvents is not null)
        {
            // When the ActiveX event connection is available, let OnDisconnected
            // retire the session first. Querying Connected while Disconnect is
            // still unwinding can issue a second cross-apartment COM call against
            // the same client; this is especially slow on the first close after
            // the control has established its transport state. Keep a delayed
            // state poll as a recovery path in case Windows omits the event.
            if (!disconnectPollTimer.Enabled)
            {
                disconnectPollTimer.Interval = RdpDisconnectPollingPolicy.InitialDelayMilliseconds(disconnectEventsAvailable: true);
                disconnectPollTimer.Start();
            }
            return;
        }

        // Without the event connection, poll immediately and continue at a short
        // interval until Connected reports that the transport has ended.
        disconnectPollTimer.Interval = RdpDisconnectPollingPolicy.InitialDelayMilliseconds(disconnectEventsAvailable: false);
        if (!disconnectPollTimer.Enabled) disconnectPollTimer.Start();
        PollDisconnectState();
    }

    private void DisconnectPollTimer_Tick(object? sender, EventArgs e)
    {
        if (rdpEvents is not null) disconnectPollTimer.Interval = RdpDisconnectPollingPolicy.PollIntervalMilliseconds;
        PollDisconnectState();
    }

    private void OnRdpDisconnected(int reason)
    {
        DiagnosticLog.WriteCode("RDP disconnect event reason", reason);
        // Register the per-connection teardown hold before notifying the UI that
        // the session is reconnectable. The UI notification is dispatched at Send
        // priority, so it can run before this COM event handler returns. Previously
        // the UI could expose Reconnect before CompleteNativeDisconnect registered
        // its lease, allowing the new ActiveX instance to race the old one.
        var result = RdpDisconnectEventOrdering.Invoke(
            CompleteNativeDisconnect,
            () => TransportDisconnected?.Invoke(this, EventArgs.Empty));
        if (result.CompletionError is not null)
            DiagnosticLog.Write("RDP disconnect completion failed", result.CompletionError);
        if (result.NotificationError is not null)
            DiagnosticLog.Write("RDP disconnect notification failed", result.NotificationError);
    }

    private async void PollDisconnectState()
    {
        var currentClient = client;
        if (baseDisposed || !disposalDeferred || currentClient is null || Interlocked.CompareExchange(ref disconnectPollInProgress, 1, 0) != 0) return;
        LogLongPendingTeardown();
        try
        {
            // Even the Connected property can cross into the native COM apartment.
            // Keep fallback polling off the dispatcher for the same reason as Disconnect.
            int connected = await RdpDisconnectRequestRunner.ReadConnectedStateAsync(() => ((MSTSCLib.IMsRdpClient)currentClient).Connected);
            if (Interlocked.Exchange(ref lastLoggedDisconnectState, connected) != connected)
                DiagnosticLog.WriteCode("RDP teardown connection state", connected);
            if (RdpDisconnectLifecycle.IsAlreadyDisconnected(connected))
                CompleteNativeDisconnect();
        }
        catch (Exception ex)
        {
            if (!disconnectPollFailureLogged)
            {
                disconnectPollFailureLogged = true;
                DiagnosticLog.Write("RDP disconnect state could not be polled", ex);
            }
        }
        finally
        {
            Interlocked.Exchange(ref disconnectPollInProgress, 0);
            // A disconnect event can complete teardown while this background COM
            // state read is still in flight. Retry retirement only after that
            // read has returned so the ActiveX object is never disposed under it.
            if (safeToDispose) ScheduleControlRetirement();
        }
    }

    private void CompleteNativeDisconnect()
    {
        bool retirementCanStart = closeLifecycle.NotifyDisconnected();
        if (baseDisposed) return;
        EnsureTeardownLease();
        // The tab can become reconnectable now, but the coordinator keeps any
        // replacement control waiting until the old ActiveX client is fully
        // retired. Windows can report disconnection before Disconnect() and
        // the client's local COM cleanup have finished unwinding.
        if (!retirementCanStart) return;
        disconnectPollTimer.Stop();
        safeToDispose = true;
        if (teardownStarted != 0)
            LogSlowNativeOperation("RDP tab-to-disconnect teardown", teardownStarted);
        ScheduleControlRetirement();
    }
    private void ReleaseTeardownLease()
    {
        RdpTeardownCoordinator.TeardownLease? lease;
        lock (teardownLeaseSync)
        {
            lease = teardownLease;
            teardownLease = null;
        }
        lease?.Dispose();
    }
    private void EnsureTeardownLease()
    {
        if (associatedConnectionId == Guid.Empty) return;
        lock (teardownLeaseSync)
            teardownLease ??= teardownCoordinator.Register(associatedConnectionId);
    }
    private void OnRdpConfirmClose(out bool close)
    {
        // Closing the WayPoint tab is explicit user consent to end the remote session.
        close = true;
    }
    private void ScheduleControlRetirement()
    {
        if (!RdpRetirementReadiness.CanRetire(
                safeToDispose,
                Interlocked.CompareExchange(ref disconnectRequestInProgress, 0, 0) != 0,
                Interlocked.CompareExchange(ref disconnectPollInProgress, 0, 0) != 0)) return;
        if (disposalQueued || baseDisposed) return;
        disposalQueued = true;
        disconnectPollTimer.Stop();
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            DisposeAfterDisconnect();
            return;
        }
        // Dispose after the disconnect callback returns. The transport handoff
        // has already been released, so local COM cleanup no longer blocks a
        // replacement session for this connection.
        dispatcher.BeginInvoke(new Action(() =>
        {
            RetireDisconnectedControl();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void RetireDisconnectedControl()
    {
        if (baseDisposed) return;
        // Retire the disconnected client immediately on its owning dispatcher.
        // The former ClearTextPassword/GatewayPassword assignments made extra
        // synchronous COM round-trips here, after the session was already gone,
        // and could keep a closed tab busy before Dispose ran. Disposing the
        // ActiveX instance releases those transient credential fields together
        // with the client.
        DisposeAfterDisconnect();
    }

    private void DisposeAfterDisconnect()
    {
        disposalDeferred = false;
        try { Dispose(); }
        catch (Exception ex)
        {
            // COM teardown failures must not escape a dispatcher callback and turn
            // one session close into WayPoint's global unhandled-error dialog.
            DiagnosticLog.Write("RDP ActiveX disposal failed", ex);
            ReleaseTeardownLease();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && baseDisposed) return;
        if (disposing && disposalDeferred && !safeToDispose) return;
        long started = disposing ? Stopwatch.GetTimestamp() : 0;
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        RdpDisposalFinalizer.Run(
            [
                () => { try { BeforeRetirement?.Invoke(); } finally { BeforeRetirement = null; } },
                resizeTimer.Stop,
                resizeTimer.Dispose,
                disconnectPollTimer.Stop,
                disconnectPollTimer.Dispose,
                () => Interlocked.Exchange(ref teardownWatchdog, null)?.Dispose(),
                () => { if (rdpEvents is not null && requestNativeFullScreen is not null) rdpEvents.OnRequestGoFullScreen -= requestNativeFullScreen; requestNativeFullScreen = null; },
                () => { if (rdpEvents is not null && requestNativeWindowed is not null) rdpEvents.OnRequestLeaveFullScreen -= requestNativeWindowed; requestNativeWindowed = null; },
                () => { if (rdpEvents is not null && requestContainerMinimize is not null) rdpEvents.OnRequestContainerMinimize -= requestContainerMinimize; requestContainerMinimize = null; },
                () => { if (rdpEvents is not null && nativeFullScreenConnected is not null) rdpEvents.OnConnected -= nativeFullScreenConnected; nativeFullScreenConnected = null; },
                () => Interlocked.Exchange(ref rdpEventSubscriptions, null)?.Dispose(ReportCleanupFailure),
                () => rdpEvents = null,
                () => disconnectedHandler = null,
                () => confirmCloseHandler = null,
                () => client = null,
                () => resizeClient = null
            ],
            () => baseDisposed = true,
            () => base.Dispose(disposing),
            ReleaseTeardownLease,
            ReportCleanupFailure);
        ReportCleanupTiming(started);
    }

    private static void ReportCleanupFailure(Exception error)
    {
        try { DiagnosticLog.Write("RDP ActiveX cleanup action failed", error); }
        catch { /* Diagnostics must not prevent later native cleanup actions. */ }
    }

    private static void ReportCleanupTiming(long started)
    {
        try { LogSlowNativeOperation("RDP ActiveX control disposal", started); }
        catch { /* Diagnostics must not prevent teardown-lease release. */ }
    }

    private static void LogSlowNativeOperation(string operation, long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        if (elapsed >= TimeSpan.FromMilliseconds(150))
            DiagnosticLog.WriteTiming(operation, elapsed);
    }

    private void LogLongPendingTeardown()
    {
        if (baseDisposed || !disposalDeferred || teardownStarted == 0) return;
        var elapsed = Stopwatch.GetElapsedTime(teardownStarted);
        if (elapsed < TimeSpan.FromSeconds(2) || Interlocked.Exchange(ref longTeardownLogged, 1) != 0) return;
        DiagnosticLog.WriteTiming("RDP teardown still pending", elapsed);
        int phase = (rdpEvents is not null ? 1 : 0) |
                    (closeLifecycle.IsDisconnected ? 2 : 0) |
                    (Interlocked.CompareExchange(ref disconnectRequestInProgress, 0, 0) != 0 ? 4 : 0) |
                    (Interlocked.CompareExchange(ref disconnectPollInProgress, 0, 0) != 0 ? 8 : 0) |
                    (safeToDispose ? 16 : 0) |
                    (disposalQueued ? 32 : 0);
        DiagnosticLog.WriteCode("RDP teardown phase flags", phase);
    }
}

internal sealed class RdpEventSubscriptionSet
{
    private Action? removeDisconnected;
    private Action? removeConfirmClose;

    private RdpEventSubscriptionSet() { }

    internal static RdpEventSubscriptionSet Attach(
        Action addDisconnected, Action removeDisconnected,
        Action addConfirmClose, Action removeConfirmClose,
        Action<Exception> reportFailure)
    {
        ArgumentNullException.ThrowIfNull(addDisconnected);
        ArgumentNullException.ThrowIfNull(removeDisconnected);
        ArgumentNullException.ThrowIfNull(addConfirmClose);
        ArgumentNullException.ThrowIfNull(removeConfirmClose);
        ArgumentNullException.ThrowIfNull(reportFailure);
        var subscriptions = new RdpEventSubscriptionSet();
        try
        {
            subscriptions.removeDisconnected = removeDisconnected;
            addDisconnected();
            subscriptions.removeConfirmClose = removeConfirmClose;
            addConfirmClose();
            return subscriptions;
        }
        catch
        {
            subscriptions.Dispose(reportFailure);
            throw;
        }
    }

    internal void Dispose(Action<Exception> reportFailure)
    {
        ArgumentNullException.ThrowIfNull(reportFailure);
        Action? removeDisconnectedAction = removeDisconnected;
        Action? removeConfirmCloseAction = removeConfirmClose;
        removeDisconnected = null;
        removeConfirmClose = null;
        RdpCleanupActions.RunBestEffort(
            new Action?[] { removeConfirmCloseAction, removeDisconnectedAction }.Where(action => action is not null).Cast<Action>(),
            reportFailure);
    }
}

internal static class RdpDisposalFinalizer
{
    internal static void Run(IEnumerable<Action> cleanupActions, Action markDisposed, Action baseDispose,
        Action releaseLease, Action<Exception> reportFailure)
    {
        ArgumentNullException.ThrowIfNull(cleanupActions);
        ArgumentNullException.ThrowIfNull(markDisposed);
        ArgumentNullException.ThrowIfNull(baseDispose);
        ArgumentNullException.ThrowIfNull(releaseLease);
        ArgumentNullException.ThrowIfNull(reportFailure);
        try { RdpCleanupActions.RunBestEffort(cleanupActions, reportFailure); }
        finally { RdpCleanupActions.RunBestEffort([markDisposed, baseDispose, releaseLease], reportFailure); }
    }
}

internal static class RdpCleanupActions
{
    internal static void RunBestEffort(IEnumerable<Action> actions, Action<Exception> reportFailure)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(reportFailure);
        foreach (Action action in actions)
        {
            try { action(); }
            catch (Exception error)
            {
                try { reportFailure(error); }
                catch { /* A failing diagnostic sink must not stop cleanup. */ }
            }
        }
    }
}

