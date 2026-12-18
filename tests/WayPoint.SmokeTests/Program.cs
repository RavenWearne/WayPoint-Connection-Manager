using WayPoint.App;
using System.IO;
using System.IO.Compression;
using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.SqlClient;
using RemoteViewing.Vnc;
using System.Windows.Input;
using System.Windows.Threading;
using System.Xml.Linq;
using System.Collections.Concurrent;

static void Check(bool value, string message) { if (!value) throw new Exception(message); }
var detachedCleanupOrder = new List<string>();
var detachedCleanup = new DetachedSessionResourceCleanup(
    _ => { detachedCleanupOrder.Add("reported"); throw new InvalidOperationException("Injected diagnostic callback failure."); },
    () => { detachedCleanupOrder.Add("handlers"); throw new InvalidOperationException("Injected event-detach failure."); },
    () => { detachedCleanupOrder.Add("pump"); throw new InvalidOperationException("Injected output-pump failure."); },
    () => detachedCleanupOrder.Add("transport"));
detachedCleanup.Dispose();
detachedCleanup.Dispose();
Check(detachedCleanupOrder.SequenceEqual(["handlers", "reported", "pump", "reported", "transport"]),
    "Detached session cleanup runs every release step once even when resource disposal and diagnostic reporting fail");
Check(!ShutdownRecoveryPolicy.ShouldConfirmSessionDisconnect(fatalShutdown: true, activeSessions: 2, confirmationEnabled: true) &&
    !ShutdownRecoveryPolicy.CanKeepRunningAfterRdpTimeout(fatalShutdown: true),
    "Fatal application errors cannot be canceled by live-session confirmation or a stuck-RDP keep-open choice");
Check(ShutdownRecoveryPolicy.ShouldConfirmSessionDisconnect(fatalShutdown: false, activeSessions: 2, confirmationEnabled: true) &&
    !ShutdownRecoveryPolicy.ShouldConfirmSessionDisconnect(fatalShutdown: false, activeSessions: 0, confirmationEnabled: true) &&
    ShutdownRecoveryPolicy.CanKeepRunningAfterRdpTimeout(fatalShutdown: false),
    "Normal user shutdown retains its session confirmation and recoverable RDP-timeout choices");
var workspaceSwitchAttempts = new WorkspaceSwitchAttemptGate();
var workspaceGenerations = new WorkspaceGenerationGate();
long delayedWriteGeneration = workspaceGenerations.Current;
var delayedWriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int staleWriteReloadCount = 0;
Task<bool> staleWriteContinuation = Task.Run(async () =>
{
    await delayedWriteGate.Task;
    return await workspaceGenerations.TryRunAsync(delayedWriteGeneration, () =>
    {
        Interlocked.Increment(ref staleWriteReloadCount);
        return Task.CompletedTask;
    });
});
workspaceGenerations.Advance();
delayedWriteGate.SetResult();
Check(!await staleWriteContinuation && staleWriteReloadCount == 0,
    "A delayed SQL mutation completion does not start a tree reload or UI continuation after its workspace has changed");
long delayedArchiveDialogGeneration = workspaceGenerations.Current;
var archiveLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var archiveListLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int staleArchiveDialogShown = 0;
Task staleArchiveDialogContinuation = Task.Run(async () =>
{
    archiveLoadStarted.SetResult();
    await archiveListLoaded.Task;
    if (workspaceGenerations.IsCurrent(delayedArchiveDialogGeneration)) Interlocked.Exchange(ref staleArchiveDialogShown, 1);
});
await archiveLoadStarted.Task;
workspaceGenerations.Advance();
archiveListLoaded.SetResult();
await staleArchiveDialogContinuation;
Check(staleArchiveDialogShown == 0,
    "A SQL archive dialog is not shown after its workspace changes while the archive list is loading");
long activeWriteGeneration = workspaceGenerations.Current;
bool activeWriteContinuationRan = false;
Check(await workspaceGenerations.TryRunAsync(activeWriteGeneration, () =>
{
    activeWriteContinuationRan = true;
    return Task.CompletedTask;
}) && activeWriteContinuationRan,
    "A mutation completion in the active SQL workspace continues normally");
var sqlCredentialRecordId = Guid.NewGuid();
var sqlCredentialNodeA = new ConnectionNode { Id = sqlCredentialRecordId, SqlWorkspaceIdentity = "server-a|shared-db" };
var sqlCredentialNodeB = new ConnectionNode { Id = sqlCredentialRecordId, SqlWorkspaceIdentity = "server-b|shared-db" };
Check(SqlConnectionCredentialKey.For(sqlCredentialNodeA) is { } credentialKeyA &&
    SqlConnectionCredentialKey.For(sqlCredentialNodeB) is { } credentialKeyB && credentialKeyA != credentialKeyB &&
    SqlConnectionCredentialKey.For(new ConnectionNode { Id = sqlCredentialRecordId }) is null,
    "Transient SQL credentials are scoped to the originating workspace as well as the connection ID");
var scopedSqlCredentials = new SqlWorkspaceCredentialStore();
var fixtureWorkspaceACredentials = new Dictionary<Guid, SqlStoredCredentials>
{
    [sqlCredentialRecordId] = new("database-a-password", "database-a-gateway")
};
scopedSqlCredentials.ReplaceSnapshot("SERVER-A|SHARED-DB", fixtureWorkspaceACredentials);
scopedSqlCredentials.CacheRdp(sqlCredentialNodeA, "user-a", "session-a", null);
Check(scopedSqlCredentials.GetStored(sqlCredentialNodeA)?.Password == "database-a-password" &&
    scopedSqlCredentials.TryGetRdp(sqlCredentialNodeA, out var cachedRdpA) && cachedRdpA.Password == "session-a" &&
    scopedSqlCredentials.GetStored(sqlCredentialNodeB) is null && !scopedSqlCredentials.TryGetRdp(sqlCredentialNodeB, out _),
    "SQL stored and RDP session credentials cannot cross into a database with a colliding record ID");
scopedSqlCredentials.ReplaceSnapshot("SERVER-B|SHARED-DB", new Dictionary<Guid, SqlStoredCredentials>
{
    [sqlCredentialRecordId] = new("database-b-password", null)
});
Check(scopedSqlCredentials.GetStored(sqlCredentialNodeA) is null && scopedSqlCredentials.CachedRdpConnectionIds.Count == 0 &&
    scopedSqlCredentials.GetStored(sqlCredentialNodeB)?.Password == "database-b-password" &&
    !scopedSqlCredentials.TryGetRdp(sqlCredentialNodeB, out _),
    "Switching the SQL credential store clears session-only secrets and activates the new workspace snapshot");
try { scopedSqlCredentials.CacheRdp(sqlCredentialNodeA, "user-a", "wrong-workspace-secret", null); throw new Exception("A foreign SQL session credential was cached"); }
catch (InvalidOperationException) { }
var transientConnectionCredentials = new TransientConnectionCredentialStore();
transientConnectionCredentials.SetGatewayPassword("LOCAL-WORKSPACE", sqlCredentialRecordId, "local-gateway-secret");
Check(transientConnectionCredentials.GetGatewayPassword("local-workspace", sqlCredentialRecordId) == "local-gateway-secret" &&
      transientConnectionCredentials.GetGatewayPassword("server-a|shared-db", sqlCredentialRecordId) is null,
    "Transient gateway credentials are scoped to a workspace and cannot cross into SQL mode with a colliding record ID");
transientConnectionCredentials.SetGatewayPassword("LOCAL-WORKSPACE", sqlCredentialRecordId, null);
Check(transientConnectionCredentials.GetGatewayPassword("local-workspace", sqlCredentialRecordId) is null,
    "Clearing a transient gateway credential removes it from the workspace-scoped cache");
WorkspaceSwitchAttempt firstWorkspaceSwitch = workspaceSwitchAttempts.BeginAttempt();
WorkspaceSwitchAttempt secondWorkspaceSwitch = workspaceSwitchAttempts.BeginAttempt();
Check(!workspaceSwitchAttempts.IsCurrent(firstWorkspaceSwitch.Generation) && firstWorkspaceSwitch.CancellationToken.IsCancellationRequested && workspaceSwitchAttempts.IsCurrent(secondWorkspaceSwitch.Generation),
    "A superseding SQL workspace attempt cancels the older work and prevents it from publishing");
workspaceSwitchAttempts.Complete(firstWorkspaceSwitch.Generation);
WorkspaceSwitchAttempt thirdWorkspaceSwitch = workspaceSwitchAttempts.BeginAttempt();
Check(!workspaceSwitchAttempts.IsCurrent(secondWorkspaceSwitch.Generation) && secondWorkspaceSwitch.CancellationToken.IsCancellationRequested && workspaceSwitchAttempts.IsCurrent(thirdWorkspaceSwitch.Generation),
    "Only the most recent SQL workspace switch attempt remains eligible to publish");
workspaceSwitchAttempts.Complete(secondWorkspaceSwitch.Generation);
WorkspaceSwitchAttempt startupSqlReconnect = workspaceSwitchAttempts.BeginAttempt();
workspaceSwitchAttempts.Complete(thirdWorkspaceSwitch.Generation);
workspaceSwitchAttempts.Invalidate();
Check(!workspaceSwitchAttempts.IsCurrent(startupSqlReconnect.Generation) && startupSqlReconnect.CancellationToken.IsCancellationRequested,
    "An explicit local workspace choice supersedes an in-flight startup SQL reconnect");
workspaceSwitchAttempts.Complete(startupSqlReconnect.Generation);
WorkspaceSwitchAttempt secondStartupSqlReconnect = workspaceSwitchAttempts.BeginAttempt();
workspaceSwitchAttempts.Invalidate();
Check(!workspaceSwitchAttempts.IsCurrent(secondStartupSqlReconnect.Generation) && secondStartupSqlReconnect.CancellationToken.IsCancellationRequested,
    "Disabling SQL startup reconnect supersedes its in-flight connection attempt");
workspaceSwitchAttempts.Complete(secondStartupSqlReconnect.Generation);
WorkspaceSwitchAttempt delayedWorkspaceSwitch = workspaceSwitchAttempts.BeginAttempt();
Task<bool> delayedWorkspaceRead = Task.Run(async () =>
{
    try
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, delayedWorkspaceSwitch.CancellationToken);
        return workspaceSwitchAttempts.IsCurrent(delayedWorkspaceSwitch.Generation);
    }
    catch (OperationCanceledException)
    {
        return !workspaceSwitchAttempts.IsCurrent(delayedWorkspaceSwitch.Generation);
    }
    finally { workspaceSwitchAttempts.Complete(delayedWorkspaceSwitch.Generation); }
});
WorkspaceSwitchAttempt replacementWorkspaceSwitch = workspaceSwitchAttempts.BeginAttempt();
Check(await delayedWorkspaceRead && workspaceSwitchAttempts.IsCurrent(replacementWorkspaceSwitch.Generation),
    "A blocked SQL connect read observes cancellation when a newer workspace attempt starts");
workspaceSwitchAttempts.Complete(replacementWorkspaceSwitch.Generation);
var sqlRefreshes = new LatestRequestGate();
LatestRequest earlierRefresh = sqlRefreshes.BeginRequest();
LatestRequest laterRefresh = sqlRefreshes.BeginRequest();
Check(!sqlRefreshes.IsCurrent(earlierRefresh.Generation) && sqlRefreshes.IsCurrent(laterRefresh.Generation) && earlierRefresh.CancellationToken.IsCancellationRequested,
    "A slower earlier SQL refresh is canceled and cannot publish after a newer refresh starts");
sqlRefreshes.Complete(earlierRefresh.Generation);
sqlRefreshes.Complete(laterRefresh.Generation);
LatestRequest failedRefresh = sqlRefreshes.BeginRequest();
LatestRequest recoveryRefresh = sqlRefreshes.BeginRequest();
Check(!sqlRefreshes.IsCurrent(failedRefresh.Generation) && sqlRefreshes.IsCurrent(recoveryRefresh.Generation) && failedRefresh.CancellationToken.IsCancellationRequested,
    "A late failure from an older SQL refresh is canceled and cannot override a newer recovery refresh");
sqlRefreshes.Complete(failedRefresh.Generation);
sqlRefreshes.Invalidate();
Check(!sqlRefreshes.IsCurrent(recoveryRefresh.Generation) && recoveryRefresh.CancellationToken.IsCancellationRequested,
    "A workspace switch cancels the current SQL read and invalidates its completion");
sqlRefreshes.Complete(recoveryRefresh.Generation);
LatestRequest delayedRefresh = sqlRefreshes.BeginRequest();
Task<bool> delayedRead = Task.Run(async () =>
{
    try
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, delayedRefresh.CancellationToken);
        return sqlRefreshes.IsCurrent(delayedRefresh.Generation);
    }
    catch (OperationCanceledException)
    {
        return !sqlRefreshes.IsCurrent(delayedRefresh.Generation);
    }
    finally { sqlRefreshes.Complete(delayedRefresh.Generation); }
});
LatestRequest replacementRefresh = sqlRefreshes.BeginRequest();
Check(await delayedRead && sqlRefreshes.IsCurrent(replacementRefresh.Generation),
    "A blocked asynchronous SQL read observes cancellation after a replacement request and cannot publish");
sqlRefreshes.Complete(replacementRefresh.Generation);
var exclusiveRefreshes = new ExclusiveOperationGate();
ExclusiveOperation firstRefreshOperation = exclusiveRefreshes.TryBegin() ?? throw new Exception("The first SQL refresh should acquire the operation gate");
Check(exclusiveRefreshes.TryBegin() is null, "Only one SQL polling or manual refresh may run at once");
Task<bool> blockedPoll = Task.Run(async () =>
{
    try
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, firstRefreshOperation.CancellationToken);
        return exclusiveRefreshes.IsCurrent(firstRefreshOperation.Generation);
    }
    catch (OperationCanceledException)
    {
        return !exclusiveRefreshes.IsCurrent(firstRefreshOperation.Generation);
    }
    finally { exclusiveRefreshes.Complete(firstRefreshOperation.Generation); }
});
exclusiveRefreshes.Invalidate();
ExclusiveOperation replacementRefreshOperation = exclusiveRefreshes.TryBegin() ?? throw new Exception("A replacement workspace should start a new refresh operation");
Check(!exclusiveRefreshes.IsCurrent(firstRefreshOperation.Generation) && firstRefreshOperation.CancellationToken.IsCancellationRequested && exclusiveRefreshes.IsCurrent(replacementRefreshOperation.Generation),
    "Invalidated SQL polling is canceled and the replacement operation stays current");
Check(await blockedPoll && exclusiveRefreshes.IsActive,
    "A blocked SQL revision read observes cancellation without releasing the replacement refresh guard");
Check(!exclusiveRefreshes.Complete(firstRefreshOperation.Generation) && exclusiveRefreshes.IsActive,
    "A stale refresh completion cannot release the replacement workspace refresh guard");
Check(exclusiveRefreshes.Complete(replacementRefreshOperation.Generation) && !exclusiveRefreshes.IsActive,
    "The current refresh completion releases its own guard");
var contextProfileA = new SqlServerProfile("sql-a.example.test", "Connections", false, "waypoint-user");
var contextProfileB = new SqlServerProfile("sql-b.example.test", "Connections", false, "waypoint-user");
var contextStore = new SqlWorkspaceContextStore();
var contextA = new SqlWorkspaceContext(contextProfileA, "sql-password-a", null);
contextStore.Publish(contextA);
Check(ReferenceEquals(contextStore.Current, contextA), "Publishing a SQL workspace exposes one immutable profile and credential snapshot");
var contextAAfterKeyVerification = contextA with { RootPassword = "verified-root-key" };
contextStore.Publish(contextAAfterKeyVerification);
Check(!contextStore.TryUpdateRootPassword(contextA, "stale-root-key") &&
    contextStore.Current?.RootPassword == "verified-root-key",
    "A stale connection-list key verification cannot overwrite a newer credential snapshot");
Check(contextStore.TryUpdateRootPassword(contextProfileA, "sql-password-a", "rotated-root-key") &&
    contextStore.Current is { Profile: var rotatedProfile, SessionPassword: "sql-password-a", RootPassword: "rotated-root-key" } && rotatedProfile == contextProfileA,
    "A committed key rotation updates the active workspace key while preserving its SQL profile and password snapshot");
var contextAAfterRotation = contextStore.Current!;
contextStore.Publish(new SqlWorkspaceContext(contextProfileB, "sql-password-b", "root-key-b"));
Check(!contextStore.TryUpdateRootPassword(contextProfileA, "sql-password-a", "late-rotation-key") &&
    !contextStore.TryUpdateRootPassword(contextAAfterRotation, "stale-key") &&
    contextStore.Current is { Profile: var activeProfileB, SessionPassword: "sql-password-b", RootPassword: "root-key-b" } && activeProfileB == contextProfileB,
    "A late key rotation from an old SQL workspace cannot overwrite the replacement workspace snapshot");
var manualRefreshOperations = new ExclusiveOperationGate();
var manualRefreshGeneration = new WorkspaceGenerationGate();
var manualRefreshCoordinator = new SqlWorkspaceRefreshCoordinator(manualRefreshOperations, manualRefreshGeneration,
    (_, _) => Task.FromResult<string?>("revision-1"));
int manualRefreshReloads = 0;
int manualRefreshFailures = 0;
bool manualRefreshSucceeded = await manualRefreshCoordinator.RefreshManuallyAsync(
    () => { manualRefreshReloads++; return Task.FromResult(true); },
    () => true,
    (_, _) => manualRefreshFailures++);
Check(manualRefreshSucceeded && manualRefreshReloads == 1 && manualRefreshFailures == 0 && !manualRefreshOperations.IsActive,
    "Manual SQL refresh reports success only after its reload completes and releases its operation gate");
bool expectedManualRefreshFailureReported = false;
bool manualRefreshArgumentFailureUnexpected = true;
bool failedManualRefreshSucceeded = await manualRefreshCoordinator.RefreshManuallyAsync(
    () => Task.FromException<bool>(new ArgumentException("Invalid SQL profile fixture.")),
    () => true,
    (exception, unexpected) =>
    {
        expectedManualRefreshFailureReported = exception is ArgumentException;
        manualRefreshArgumentFailureUnexpected = unexpected;
    });
Check(!failedManualRefreshSucceeded && expectedManualRefreshFailureReported && !manualRefreshArgumentFailureUnexpected && !manualRefreshOperations.IsActive,
    "Expected SQL profile argument failures are reported as recoverable during manual refresh");
var staleManualRefreshOperations = new ExclusiveOperationGate();
var staleManualRefreshGeneration = new WorkspaceGenerationGate();
var manualReloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var manualReloadResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
int staleManualRefreshFailures = 0;
var staleManualRefreshCoordinator = new SqlWorkspaceRefreshCoordinator(staleManualRefreshOperations, staleManualRefreshGeneration,
    (_, _) => Task.FromResult<string?>("unused"));
Task<bool> staleManualRefresh = staleManualRefreshCoordinator.RefreshManuallyAsync(
    async () => { manualReloadStarted.TrySetResult(); return await manualReloadResult.Task; },
    () => true,
    (_, _) => staleManualRefreshFailures++);
await manualReloadStarted.Task;
staleManualRefreshGeneration.Advance();
manualReloadResult.SetResult(true);
Check(!await staleManualRefresh && staleManualRefreshFailures == 0 && !staleManualRefreshOperations.IsActive,
    "A successful manual SQL reload completing after a workspace switch is discarded");
var staleManualFailureOperations = new ExclusiveOperationGate();
var staleManualFailureGeneration = new WorkspaceGenerationGate();
var manualFailureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var manualFailureResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
int staleManualFailureCallbacks = 0;
var staleManualFailureCoordinator = new SqlWorkspaceRefreshCoordinator(staleManualFailureOperations, staleManualFailureGeneration,
    (_, _) => Task.FromResult<string?>("unused"));
Task<bool> staleManualFailure = staleManualFailureCoordinator.RefreshManuallyAsync(
    async () => { manualFailureStarted.TrySetResult(); return await manualFailureResult.Task; },
    () => true,
    (_, _) => staleManualFailureCallbacks++);
await manualFailureStarted.Task;
staleManualFailureGeneration.Advance();
manualFailureResult.SetException(new IOException("Stale manual SQL refresh failure fixture."));
Check(!await staleManualFailure && staleManualFailureCallbacks == 0 && !staleManualFailureOperations.IsActive,
    "A manual refresh failure from an old workspace cannot overwrite the replacement workspace status");
var serializedRefreshCoordinator = new SqlWorkspaceRefreshCoordinator(new ExclusiveOperationGate(), new WorkspaceGenerationGate(),
    (_, _) => Task.FromResult<string?>("revision-after-write"));
var serializedPollReloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finishSerializedPollReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int serializedPollReloads = 0;
int committedWriteReloads = 0;
Task serializedPoll = serializedRefreshCoordinator.PollAsync(
    new SqlWorkspaceContext(contextProfileA, "sql-password-a", null),
    priorRefreshFailed: false,
    previousRevision: "revision-before-write",
    reloadWorkspace: async _ =>
    {
        Interlocked.Increment(ref serializedPollReloads);
        serializedPollReloadStarted.TrySetResult();
        await finishSerializedPollReload.Task;
    },
    handleFailure: (_, _) => throw new Exception("The serialized poll should not fail."));
await serializedPollReloadStarted.Task;
bool committedReloadStarted = false;
Task<bool> committedWriteReload = serializedRefreshCoordinator.RefreshAfterCommittedWriteAsync(
    expectedWorkspaceGeneration: 0,
    reloadWorkspace: () =>
    {
        committedReloadStarted = true;
        Interlocked.Increment(ref committedWriteReloads);
        return Task.FromResult(true);
    });
Check(!committedReloadStarted,
    "A committed-write reload waits for an in-flight poll reload instead of superseding it");
finishSerializedPollReload.SetResult();
await serializedPoll;
Check(await committedWriteReload && committedReloadStarted && serializedPollReloads == 1 && committedWriteReloads == 1,
    "A committed SQL write completes its own successful reload after the earlier poll finishes");
var activeCommittedWriteCoordinator = new SqlWorkspaceRefreshCoordinator(new ExclusiveOperationGate(), new WorkspaceGenerationGate(),
    (_, _) => Task.FromResult<string?>("revision-after-write"));
var activeCommittedReloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finishActiveCommittedReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int pollReloadsDuringCommittedRefresh = 0;
Task<bool> activeCommittedReload = activeCommittedWriteCoordinator.RefreshAfterCommittedWriteAsync(
    expectedWorkspaceGeneration: 0,
    reloadWorkspace: async () =>
    {
        activeCommittedReloadStarted.TrySetResult();
        await finishActiveCommittedReload.Task;
        return true;
    });
await activeCommittedReloadStarted.Task;
await activeCommittedWriteCoordinator.PollAsync(
    new SqlWorkspaceContext(contextProfileA, "sql-password-a", null),
    priorRefreshFailed: false,
    previousRevision: "revision-before-write",
    reloadWorkspace: _ => { Interlocked.Increment(ref pollReloadsDuringCommittedRefresh); return Task.CompletedTask; },
    handleFailure: (_, _) => throw new Exception("A skipped poll should not fail."));
finishActiveCommittedReload.SetResult();
Check(await activeCommittedReload && pollReloadsDuringCommittedRefresh == 0,
    "A background poll skips while a committed-write refresh is active and cannot cancel its publication");
var pollRefreshOperations = new ExclusiveOperationGate();
var pollRefreshGeneration = new WorkspaceGenerationGate();
int revisionReads = 0;
int pollRefreshReloads = 0;
int pollRefreshFailures = 0;
bool pollReloadRecheckedSchema = true;
var pollRefreshCoordinator = new SqlWorkspaceRefreshCoordinator(pollRefreshOperations, pollRefreshGeneration,
    (_, _) => { revisionReads++; return Task.FromResult<string?>("revision-2"); });
await pollRefreshCoordinator.PollAsync(new SqlWorkspaceContext(contextProfileA, "sql-password-a", null),
    priorRefreshFailed: false, previousRevision: "revision-1",
    reloadWorkspace: recheckSchema => { pollRefreshReloads++; pollReloadRecheckedSchema = recheckSchema; return Task.CompletedTask; },
    handleFailure: (_, _) => pollRefreshFailures++);
Check(revisionReads == 1 && pollRefreshReloads == 1 && !pollReloadRecheckedSchema && pollRefreshFailures == 0 && !pollRefreshOperations.IsActive,
    "Background SQL refresh reloads once after a changed revision and releases its operation gate");
await pollRefreshCoordinator.PollAsync(new SqlWorkspaceContext(contextProfileA, "sql-password-a", null),
    priorRefreshFailed: false, previousRevision: "revision-2",
    reloadWorkspace: _ => { pollRefreshReloads++; return Task.CompletedTask; },
    handleFailure: (_, _) => pollRefreshFailures++);
Check(revisionReads == 2 && pollRefreshReloads == 1 && pollRefreshFailures == 0,
    "Background SQL refresh skips tree reload when the revision is unchanged");
await pollRefreshCoordinator.PollAsync(new SqlWorkspaceContext(contextProfileA, "sql-password-a", null),
    priorRefreshFailed: true, previousRevision: "revision-2",
    reloadWorkspace: recheckSchema => { pollRefreshReloads++; pollReloadRecheckedSchema = recheckSchema; return Task.CompletedTask; },
    handleFailure: (_, _) => pollRefreshFailures++);
Check(revisionReads == 3 && pollRefreshReloads == 2 && pollReloadRecheckedSchema && pollRefreshFailures == 0,
    "A previously failed background refresh forces a schema-rechecking tree reload even when the revision is unchanged");
bool pollArgumentFailureReported = false;
bool pollArgumentFailureUnexpected = true;
var pollArgumentFailureCoordinator = new SqlWorkspaceRefreshCoordinator(new ExclusiveOperationGate(), new WorkspaceGenerationGate(),
    (_, _) => Task.FromException<string?>(new ArgumentException("Invalid SQL profile fixture.")));
await pollArgumentFailureCoordinator.PollAsync(new SqlWorkspaceContext(contextProfileA, "sql-password-a", null),
    priorRefreshFailed: false, previousRevision: "revision-1",
    reloadWorkspace: _ => Task.CompletedTask,
    handleFailure: (exception, unexpected) =>
    {
        pollArgumentFailureReported = exception is ArgumentException;
        pollArgumentFailureUnexpected = unexpected;
    });
Check(pollArgumentFailureReported && !pollArgumentFailureUnexpected,
    "Expected SQL profile argument failures are classified consistently during background polling");
var stalePollOperations = new ExclusiveOperationGate();
var stalePollWorkspaceGeneration = new WorkspaceGenerationGate();
var stalePollReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var stalePollRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
int stalePollReloads = 0;
int stalePollFailures = 0;
var stalePollCoordinator = new SqlWorkspaceRefreshCoordinator(stalePollOperations, stalePollWorkspaceGeneration,
    async (_, _) => { stalePollReadStarted.TrySetResult(); return await stalePollRead.Task; });
Task stalePoll = stalePollCoordinator.PollAsync(new SqlWorkspaceContext(contextProfileA, "sql-password-a", null),
    priorRefreshFailed: false, previousRevision: "revision-1",
    reloadWorkspace: _ => { stalePollReloads++; return Task.CompletedTask; },
    handleFailure: (_, _) => stalePollFailures++);
await stalePollReadStarted.Task;
stalePollWorkspaceGeneration.Advance();
stalePollRead.SetResult("revision-2");
await stalePoll;
Check(stalePollReloads == 0 && stalePollFailures == 0 && !stalePollOperations.IsActive,
    "A background SQL poll completing after a workspace switch cannot reload or publish into the replacement workspace");
var staleFailureOperations = new ExclusiveOperationGate();
var staleFailureWorkspaceGeneration = new WorkspaceGenerationGate();
var staleFailureReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var staleFailureRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
int staleFailureCallbacks = 0;
var staleFailureCoordinator = new SqlWorkspaceRefreshCoordinator(staleFailureOperations, staleFailureWorkspaceGeneration,
    async (_, _) => { staleFailureReadStarted.TrySetResult(); return await staleFailureRead.Task; });
Task stalePollFailure = staleFailureCoordinator.PollAsync(new SqlWorkspaceContext(contextProfileA, "sql-password-a", null),
    priorRefreshFailed: false, previousRevision: "revision-1",
    reloadWorkspace: _ => Task.CompletedTask,
    handleFailure: (_, _) => staleFailureCallbacks++);
await staleFailureReadStarted.Task;
staleFailureWorkspaceGeneration.Advance();
staleFailureRead.SetException(new IOException("Stale SQL refresh failure fixture."));
await stalePollFailure;
Check(staleFailureCallbacks == 0 && !staleFailureOperations.IsActive,
    "A failed SQL poll from an old workspace cannot overwrite the replacement workspace status");
contextStore.Clear();
Check(contextStore.Current is null, "Clearing a SQL workspace atomically removes its entire profile and credential snapshot");
var treeLoadProfile = new SqlServerProfile("tree-load.example.test", "Connections", false, "waypoint-user");
var rememberedTree = new SqlConnectionTreeReadResult(Array.Empty<ConnectionNode>(), 0, 0,
    CredentialsUnlocked: true, SuppliedRootPasswordAuthenticated: true);
string? observedTreeLoadRootPassword = null;
var treeLoader = new SqlWorkspaceTreeLoader((profile, sessionPassword, cancellationToken, rootPassword) =>
{
    Check(profile == treeLoadProfile && sessionPassword == "tree-load-sql-password" && !cancellationToken.IsCancellationRequested,
        "SQL tree loading keeps its captured profile, SQL session credential, and cancellation token together");
    observedTreeLoadRootPassword = rootPassword;
    return Task.FromResult(rememberedTree);
});
var acceptedRememberedTree = await treeLoader.LoadAsync(treeLoadProfile, "tree-load-sql-password", "remembered-root-key", CancellationToken.None);
Check(ReferenceEquals(acceptedRememberedTree.Tree, rememberedTree) && acceptedRememberedTree.RootPassword == "remembered-root-key" &&
    !acceptedRememberedTree.RememberedRootPasswordRejected && observedTreeLoadRootPassword == "remembered-root-key",
    "An authenticated remembered SQL root key is retained with the loaded tree");
var defaultUnlockedTree = new SqlConnectionTreeReadResult(Array.Empty<ConnectionNode>(), 0, 0, CredentialsUnlocked: true);
var rejectedRememberedLoader = new SqlWorkspaceTreeLoader((_, _, _, _) => Task.FromResult(defaultUnlockedTree));
var rejectedRememberedTree = await rejectedRememberedLoader.LoadAsync(treeLoadProfile, null, "wrong-root-key", CancellationToken.None);
Check(rejectedRememberedTree.RememberedRootPasswordRejected &&
    rejectedRememberedTree.RootPassword == MRemoteNgSqlCredentialCrypto.DefaultRootKey &&
    ReferenceEquals(rejectedRememberedTree.Tree, defaultUnlockedTree),
    "A rejected remembered key falls back only when the reader confirms the default mRemoteNG key unlocked credentials");
var defaultKeyTree = await rejectedRememberedLoader.LoadAsync(treeLoadProfile, null, null, CancellationToken.None);
Check(!defaultKeyTree.RememberedRootPasswordRejected &&
    defaultKeyTree.RootPassword == MRemoteNgSqlCredentialCrypto.DefaultRootKey,
    "A default-key SQL tree remembers the key needed for later credential writes");
var lockedTree = new SqlConnectionTreeReadResult(Array.Empty<ConnectionNode>(), 0, 0, RequiresMasterPassword: true);
var lockedTreeLoader = new SqlWorkspaceTreeLoader((_, _, _, _) => Task.FromResult(lockedTree));
var lockedTreeLoad = await lockedTreeLoader.LoadAsync(treeLoadProfile, null, null, CancellationToken.None);
Check(lockedTreeLoad.RootPassword is null && ReferenceEquals(lockedTreeLoad.Tree, lockedTree),
    "An encrypted SQL tree requiring a master key does not invent or retain an unverified key");
var promptedTree = rememberedTree with { SuppliedRootPasswordAuthenticated = true };
var promptedTreeLoader = new SqlWorkspaceTreeLoader((_, _, _, suppliedRootPassword) =>
{
    observedTreeLoadRootPassword = suppliedRootPassword;
    return Task.FromResult(promptedTree);
});
var promptedTreeLoad = await promptedTreeLoader.LoadWithRootPasswordAsync(treeLoadProfile, null, "prompted-root-key", CancellationToken.None);
Check(ReferenceEquals(promptedTreeLoad, promptedTree) && observedTreeLoadRootPassword == "prompted-root-key",
    "A user-entered mRemoteNG root key is passed through for explicit authentication");
var mutationProfile = new SqlServerProfile("mutation.example.test", "Connections", false, "operator");
var mutationContext = new SqlWorkspaceContext(mutationProfile, "session-secret", "root-secret");
var mutationContexts = new SqlWorkspaceContextStore();
mutationContexts.Publish(mutationContext);
var mutationGenerations = new WorkspaceGenerationGate();
var mutationWriter = new FakeSqlWorkspaceMutationWriter();
var mutationNode = new ConnectionNode { Name = "Mutation coordinator probe", Protocol = "RDP", Host = "mutation.example.test" };
Guid mutationSelectionId = Guid.NewGuid();
Guid mutationExpandId = Guid.NewGuid();
int mutationWriterFactoryCalls = 0;
int mutationRefreshCalls = 0;
var coordinator = new SqlWorkspaceMutationCoordinator(mutationContexts, mutationGenerations,
    context => { mutationWriterFactoryCalls++; Check(ReferenceEquals(context, mutationContext), "The mutation coordinator supplies one captured SQL context snapshot"); return mutationWriter; },
    (selectedId, expandFolderId, generation) =>
    {
        mutationRefreshCalls++;
        Check(selectedId == mutationSelectionId && expandFolderId == mutationExpandId && generation == mutationGenerations.Current,
            "A successful mutation refresh is scoped to its selected row, expanded folder and captured workspace generation");
        return Task.FromResult(true);
    });
var mutationExecution = await coordinator.ExecuteAsync(mutationGenerations.Current,
    (writer, cancellationToken) => writer.UpdateAsync(mutationNode, "smoke", cancellationToken),
    selectId: mutationSelectionId, expandFolderId: mutationExpandId);
Check(mutationExecution is { WorkspaceCurrent: true, RefreshSucceeded: true } && mutationWriter.Writes == 1 && mutationWriterFactoryCalls == 1 && mutationRefreshCalls == 1,
    "The SQL mutation coordinator delegates the write and publishes exactly one refresh for the active workspace");
Guid duplicateCleanupBatch = Guid.NewGuid();
var duplicateCleanupWriter = new FakeSqlWorkspaceMutationWriter { DeleteConnectionsBatchId = duplicateCleanupBatch };
int duplicateCleanupRefreshes = 0;
var duplicateCleanupCoordinator = new SqlWorkspaceMutationCoordinator(mutationContexts, mutationGenerations,
    _ => duplicateCleanupWriter,
    (_, _, _) => { duplicateCleanupRefreshes++; return Task.FromResult(true); });
var duplicateCleanupTargets = new[]
{
    new ConnectionNode { Name = "Duplicate one", Protocol = "RDP", Host = "duplicate.example.test" },
    new ConnectionNode { Name = "Duplicate two", Protocol = "SSH", Host = "duplicate.example.test" }
};
var duplicateCleanupResult = await duplicateCleanupCoordinator.ExecuteAsync(mutationGenerations.Current,
    (writer, cancellationToken) => writer.DeleteConnectionsAsync(duplicateCleanupTargets, "smoke", cancellationToken));
Check(duplicateCleanupResult is { Value: var value, WorkspaceCurrent: true, RefreshSucceeded: true } &&
      value == duplicateCleanupBatch && duplicateCleanupWriter.Writes == 1 && duplicateCleanupRefreshes == 1,
    "SQL duplicate cleanup delegates one targeted batch operation and refreshes the active tree after commit");

int failedRefreshCalls = 0;
var refreshFailureCoordinator = new SqlWorkspaceMutationCoordinator(mutationContexts, mutationGenerations,
    _ => mutationWriter,
    (_, _, _) => { failedRefreshCalls++; return Task.FromResult(false); });
var committedRefreshFailure = await refreshFailureCoordinator.ExecuteAsync(mutationGenerations.Current,
    (writer, cancellationToken) => writer.UpdateAsync(mutationNode, "smoke", cancellationToken));
Check(committedRefreshFailure is { Value: true, WorkspaceCurrent: true, RefreshSucceeded: false } && failedRefreshCalls == 1,
    "A committed SQL mutation remains distinguishable from its failed post-write refresh");

var injectedPostWriteRefreshFailure = new InvalidOperationException("Injected committed refresh failure");
int throwingRefreshCalls = 0;
int writesBeforeThrowingRefresh = mutationWriter.Writes;
var throwingRefreshCoordinator = new SqlWorkspaceMutationCoordinator(mutationContexts, mutationGenerations,
    _ => mutationWriter,
    (_, _, _) => { throwingRefreshCalls++; throw injectedPostWriteRefreshFailure; });
SqlWorkspaceMutationRefreshException? committedThrowingRefresh = null;
try
{
    await throwingRefreshCoordinator.ExecuteAsync(mutationGenerations.Current,
        (writer, cancellationToken) => writer.UpdateAsync(mutationNode, "smoke", cancellationToken));
}
catch (SqlWorkspaceMutationRefreshException error) { committedThrowingRefresh = error; }
Check(committedThrowingRefresh is not null && ReferenceEquals(committedThrowingRefresh.InnerException, injectedPostWriteRefreshFailure) &&
      throwingRefreshCalls == 1 && mutationWriter.Writes == writesBeforeThrowingRefresh + 1,
    "A refresh exception after a successful SQL write is surfaced as committed-refresh failure, preserving its cause");

var failedWriteWriter = new FakeSqlWorkspaceMutationWriter { FailureAfterWrite = new InvalidOperationException("injected write failure") };
int failedWriteRefreshCalls = 0;
var failedWriteCoordinator = new SqlWorkspaceMutationCoordinator(mutationContexts, mutationGenerations,
    _ => failedWriteWriter,
    (_, _, _) => { failedWriteRefreshCalls++; return Task.FromResult(true); });
bool writeFailurePropagated = false;
try
{
    await failedWriteCoordinator.ExecuteAsync(mutationGenerations.Current,
        (writer, cancellationToken) => writer.UpdateAsync(mutationNode, "smoke", cancellationToken));
}
catch (InvalidOperationException) { writeFailurePropagated = true; }
Check(writeFailurePropagated && failedWriteRefreshCalls == 0,
    "A SQL mutation failure propagates to its operation boundary without running a success refresh");

var delayedMutationGenerations = new WorkspaceGenerationGate();
var delayedMutationContexts = new SqlWorkspaceContextStore();
delayedMutationContexts.Publish(mutationContext);
var delayedMutationWriter = new FakeSqlWorkspaceMutationWriter();
var delayedWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finishDelayedWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
delayedMutationWriter.BeforeWrite = async cancellationToken =>
{
    delayedWriteStarted.TrySetResult();
    await finishDelayedWrite.Task.WaitAsync(cancellationToken);
};
int staleMutationRefreshCalls = 0;
var delayedCoordinator = new SqlWorkspaceMutationCoordinator(delayedMutationContexts, delayedMutationGenerations,
    _ => delayedMutationWriter,
    (_, _, _) => { staleMutationRefreshCalls++; return Task.FromResult(true); });
long delayedMutationGeneration = delayedMutationGenerations.Current;
Task<SqlWorkspaceMutationResult<Guid>> delayedMutation = delayedCoordinator.ExecuteAsync<Guid>(delayedMutationGeneration,
    (writer, cancellationToken) => writer.DeleteSubtreeAsync(mutationNode, "smoke", cancellationToken));
await delayedWriteStarted.Task;
delayedMutationGenerations.Advance();
finishDelayedWrite.SetResult();
var staleMutationExecution = await delayedMutation;
Check(!staleMutationExecution.WorkspaceCurrent && !staleMutationExecution.RefreshSucceeded && staleMutationRefreshCalls == 0,
    "A SQL mutation that finishes after a workspace switch cannot refresh or publish against the replacement workspace");

long supersededMutationGeneration = delayedMutationGenerations.Current;
delayedMutationGenerations.Advance();
bool supersededMutationRejected = false;
try
{
    await delayedCoordinator.ExecuteAsync(supersededMutationGeneration,
        (writer, cancellationToken) => writer.UpdateAsync(mutationNode, "smoke", cancellationToken));
}
catch (OperationCanceledException) { supersededMutationRejected = true; }
Check(supersededMutationRejected && delayedMutationWriter.Writes == 1 && staleMutationRefreshCalls == 0,
    "A mutation whose captured workspace is already stale is rejected before any writer method runs");
static SqlSchemaReport PreparedSchemaReport()
{
    static SqlColumnSchema C(string name, string type, short length, bool nullable = false, bool identity = false, byte precision = 0, byte scale = 0) =>
        new(name, type, length, precision, scale, nullable, identity, null,
            type is "varchar" or "nvarchar" or "char" or "nchar" ? "SQL_Latin1_General_CP1_CI_AS" : null);
    static SqlIndexSchema Pk(string name) => new(name, true, true, [name]);
    var cons = new[] { C("ConstantID", "varchar", 128, true), C("ParentID", "varchar", 128, true), C("PositionID", "int", 4), C("LastChange", "datetime", 8), C("Name", "varchar", 128), C("Type", "varchar", 32), C("Hostname", "varchar", 512, true), C("Protocol", "varchar", 32), C("Port", "int", 4), C("Username", "varchar", 512, true), C("WayPointOptions", "nvarchar", -1, true), C("WayPointRowVersion", "timestamp", 8) };
    var root = new[] { C("Name", "varchar", 2048), C("Export", "bit", 1), C("Protected", "varchar", 4048), C("ConfVersion", "float", 8) };
    var update = new[] { C("LastUpdate", "datetime", 8, true) };
    var archive = cons.Where(column => column.Name != "WayPointRowVersion").Concat(new[] { C("ArchiveId", "bigint", 8, identity: true), C("ArchiveBatchId", "uniqueidentifier", 16), C("ArchivedAt", "datetime2", 8, precision: 23, scale: 3), C("Operation", "varchar", 16), C("Actor", "nvarchar", 256) }).ToArray();
    var audit = new[] { C("AuditId", "bigint", 8, identity: true), C("OperationId", "uniqueidentifier", 16), C("Operation", "varchar", 16), C("ConnectionId", "uniqueidentifier", 16, true), C("ParentId", "uniqueidentifier", 16, true), C("OccurredAt", "datetime2", 8, precision: 23, scale: 3), C("Actor", "nvarchar", 256), C("BeforeVersion", "varbinary", 8, true), C("AfterVersion", "varbinary", 8, true), C("ItemCount", "int", 4) };
    var version = new[] { C("Version", "int", 4), C("InstalledAt", "datetime2", 8, precision: 23, scale: 3), C("InstalledBy", "nvarchar", 256) };
    var workspaceRevision = new[] { C("Id", "tinyint", 1), C("Revision", "bigint", 8) };
    static SqlTableSchema Table(string name, SqlColumnSchema[] columns, SqlIndexSchema[] indexes) => new("dbo", name, columns.Select(column => column.Name).ToArray(), columns, indexes);
    var tables = new Dictionary<string, SqlTableSchema>(StringComparer.OrdinalIgnoreCase)
    {
        ["dbo.tblCons"] = Table("tblCons", cons, [new SqlIndexSchema("UX_ConstantID", true, false, ["ConstantID"]) ]),
        ["dbo.tblRoot"] = Table("tblRoot", root, []),
        ["dbo.tblUpdate"] = Table("tblUpdate", update, []),
        ["dbo.WayPointConnectionArchive"] = Table("WayPointConnectionArchive", archive, [Pk("ArchiveId"), new SqlIndexSchema("IX_ArchiveBatch", false, false, ["ArchiveBatchId", "ArchiveId"]) ]),
        ["dbo.WayPointConnectionAudit"] = Table("WayPointConnectionAudit", audit, [Pk("AuditId"), new SqlIndexSchema("IX_Operation", false, false, ["OperationId", "AuditId"]) ]),
        ["dbo.WayPointSchemaVersion"] = Table("WayPointSchemaVersion", version, [Pk("Version")]),
        ["dbo.WayPointWorkspaceRevision"] = Table("WayPointWorkspaceRevision", workspaceRevision, [Pk("Id")])
    };
    return new SqlSchemaReport("Local test", "Synthetic", tables, "synthetic", LooksLikeMRemoteNg: true);
}
static SqlSchemaReport ChangeColumn(SqlSchemaReport report, string tableName, string columnName, Func<SqlColumnSchema, SqlColumnSchema?> change)
{
    var tables = new Dictionary<string, SqlTableSchema>(report.Tables, StringComparer.OrdinalIgnoreCase);
    var table = tables[tableName];
    var columns = table.ColumnDetails!.Select(column => column.Name.Equals(columnName, StringComparison.OrdinalIgnoreCase)
        ? change(column) : column).Where(column => column is not null).Cast<SqlColumnSchema>().ToArray();
    tables[tableName] = table with { Columns = columns.Select(column => column.Name).ToArray(), ColumnDetails = columns };
    return report with { Tables = tables };
}
MultiMonitorRdpChecks.Run();
if (args.SequenceEqual(new[] { "--multimon" })) { Console.WriteLine("Multi-monitor RDP checks passed."); return; }
var okDialogChoices = WayPointMessageDialog.GetChoices(System.Windows.MessageBoxButton.OK);
Check(okDialogChoices.Length == 1 && okDialogChoices[0] is { Label: "OK", Result: System.Windows.MessageBoxResult.OK, Primary: true } && WayPointMessageDialog.GetCloseResult(System.Windows.MessageBoxButton.OK) == System.Windows.MessageBoxResult.OK,
    "The themed OK dialog exposes one default action and closes with OK");
var okCancelDialogChoices = WayPointMessageDialog.GetChoices(System.Windows.MessageBoxButton.OKCancel);
Check(okCancelDialogChoices.Length == 2 && okCancelDialogChoices[0] is { Label: "OK", Primary: true } && okCancelDialogChoices[1] is { Label: "Cancel", Cancel: true } && WayPointMessageDialog.GetCloseResult(System.Windows.MessageBoxButton.OKCancel) == System.Windows.MessageBoxResult.Cancel,
    "Closing a themed OK/Cancel dialog resolves to Cancel");
var yesNoDialogChoices = WayPointMessageDialog.GetChoices(System.Windows.MessageBoxButton.YesNo);
Check(yesNoDialogChoices.Length == 2 && yesNoDialogChoices[0] is { Label: "Yes", Result: System.Windows.MessageBoxResult.Yes, Primary: true } && yesNoDialogChoices[1] is { Label: "No", Result: System.Windows.MessageBoxResult.No, Cancel: true } && WayPointMessageDialog.GetCloseResult(System.Windows.MessageBoxButton.YesNo) == System.Windows.MessageBoxResult.No,
    "Closing a themed Yes/No confirmation cannot confirm the action");
var yesNoCancelDialogChoices = WayPointMessageDialog.GetChoices(System.Windows.MessageBoxButton.YesNoCancel);
Check(yesNoCancelDialogChoices.Length == 3 && yesNoCancelDialogChoices[0].Primary && !yesNoCancelDialogChoices[1].Cancel && yesNoCancelDialogChoices[2] is { Label: "Cancel", Cancel: true } && WayPointMessageDialog.GetCloseResult(System.Windows.MessageBoxButton.YesNoCancel) == System.Windows.MessageBoxResult.Cancel,
    "Closing a themed Yes/No/Cancel dialog resolves to Cancel");
var validPreparedSchema = PreparedSchemaReport();
Check(SqlWorkspaceSchemaManager.HasValidPreparedSchema(validPreparedSchema), "A complete supported SQL schema passes metadata readiness validation");
Check(SqlWorkspaceSchemaManager.HasValidBaseSchema(validPreparedSchema), "The supported mRemoteNG base schema passes migration preflight validation");
var requiredBaseColumns = new (string Table, string Name, string Type, short Length, bool Nullable)[]
{
    ("dbo.tblCons", "ConstantID", "varchar", 128, true), ("dbo.tblCons", "ParentID", "varchar", 128, true),
    ("dbo.tblCons", "PositionID", "int", 4, false), ("dbo.tblCons", "LastChange", "datetime", 8, false),
    ("dbo.tblCons", "Name", "varchar", 128, false), ("dbo.tblCons", "Type", "varchar", 32, false),
    ("dbo.tblCons", "Hostname", "varchar", 512, true), ("dbo.tblCons", "Protocol", "varchar", 32, false),
    ("dbo.tblCons", "Port", "int", 4, false), ("dbo.tblCons", "Username", "varchar", 512, true),
    ("dbo.tblRoot", "Name", "varchar", 2048, false), ("dbo.tblRoot", "Export", "bit", 1, false),
    ("dbo.tblRoot", "Protected", "varchar", 4048, false), ("dbo.tblRoot", "ConfVersion", "float", 8, false),
    ("dbo.tblUpdate", "LastUpdate", "datetime", 8, true)
};
foreach (var required in requiredBaseColumns)
{
    Check(!SqlWorkspaceSchemaManager.HasValidBaseSchema(ChangeColumn(validPreparedSchema, required.Table, required.Name, _ => null)),
        $"Migration preflight rejects missing base column {required.Table}.{required.Name}");
    Check(!SqlWorkspaceSchemaManager.HasValidBaseSchema(ChangeColumn(validPreparedSchema, required.Table, required.Name, column => column with { DataType = "sql_variant" })),
        $"Migration preflight rejects the wrong type for {required.Table}.{required.Name}");
    Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(ChangeColumn(validPreparedSchema, required.Table, required.Name, _ => null)),
        $"Missing required base column {required.Table}.{required.Name} is rejected");
    Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(ChangeColumn(validPreparedSchema, required.Table, required.Name, column => column with { DataType = "sql_variant" })),
        $"Wrong type for required base column {required.Table}.{required.Name} is rejected");
    Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(ChangeColumn(validPreparedSchema, required.Table, required.Name, column => column with { MaxLengthBytes = (short)(required.Length == 1 ? 2 : required.Length - 1) })),
        $"Wrong size for required base column {required.Table}.{required.Name} is rejected");
    Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(ChangeColumn(validPreparedSchema, required.Table, required.Name, column => column with { IsNullable = !required.Nullable })),
        $"Wrong nullability for required base column {required.Table}.{required.Name} is rejected");
    Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(ChangeColumn(validPreparedSchema, required.Table, required.Name, column => column with { IsIdentity = true })),
        $"Unexpected identity for required base column {required.Table}.{required.Name} is rejected");
}
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(SqlSchemaInspector.CreateReport("Local test", "empty", new Dictionary<string, SqlTableSchema>())), "An empty schema is rejected");
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(validPreparedSchema with { LooksLikeMRemoteNg = false }), "A schema missing required mRemoteNG structure is rejected");
var noOptionsSchema = PreparedSchemaReport();
var noOptionsTables = (Dictionary<string, SqlTableSchema>)noOptionsSchema.Tables;
noOptionsTables["dbo.tblCons"] = noOptionsTables["dbo.tblCons"] with { Columns = noOptionsTables["dbo.tblCons"].Columns.Where(name => name != "WayPointOptions").ToArray(), ColumnDetails = noOptionsTables["dbo.tblCons"].ColumnDetails!.Where(column => column.Name != "WayPointOptions").ToArray() };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(noOptionsSchema), "Missing SQL options payload column is rejected");
var invalidVersionSchema = PreparedSchemaReport();
var invalidVersionTables = (Dictionary<string, SqlTableSchema>)invalidVersionSchema.Tables;
invalidVersionTables["dbo.tblCons"] = invalidVersionTables["dbo.tblCons"] with { ColumnDetails = invalidVersionTables["dbo.tblCons"].ColumnDetails!.Select(column => column.Name == "WayPointRowVersion" ? column with { DataType = "binary" } : column).ToArray() };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(invalidVersionSchema), "An unsupported rowversion type is rejected");
var invalidVersionSizeSchema = ChangeColumn(validPreparedSchema, "dbo.tblCons", "WayPointRowVersion", column => column with { MaxLengthBytes = 4 });
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(invalidVersionSizeSchema), "A rowversion column with an invalid size is rejected");
var noUniqueIdSchema = PreparedSchemaReport();
((Dictionary<string, SqlTableSchema>)noUniqueIdSchema.Tables)["dbo.tblCons"] = noUniqueIdSchema.Tables["dbo.tblCons"] with { Indexes = [] };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(noUniqueIdSchema), "A connection table without a unique ID index is rejected");
var filteredUniqueIdSchema = PreparedSchemaReport();
((Dictionary<string, SqlTableSchema>)filteredUniqueIdSchema.Tables)["dbo.tblCons"] = filteredUniqueIdSchema.Tables["dbo.tblCons"] with
{ Indexes = [new SqlIndexSchema("UX_ConstantID", true, false, ["ConstantID"], HasFilter: true)] };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(filteredUniqueIdSchema), "A filtered unique ID index does not prove table-wide uniqueness");
var disabledUniqueIdSchema = PreparedSchemaReport();
((Dictionary<string, SqlTableSchema>)disabledUniqueIdSchema.Tables)["dbo.tblCons"] = disabledUniqueIdSchema.Tables["dbo.tblCons"] with
{ Indexes = [new SqlIndexSchema("UX_ConstantID", true, false, ["ConstantID"], IsDisabled: true)] };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(disabledUniqueIdSchema), "A disabled unique ID index does not prove table-wide uniqueness");
var missingArchiveSchema = PreparedSchemaReport();
((Dictionary<string, SqlTableSchema>)missingArchiveSchema.Tables).Remove("dbo.WayPointConnectionArchive");
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(missingArchiveSchema), "A missing archive table is rejected");
var mismatchedArchiveSchema = PreparedSchemaReport();
var mismatchedArchiveTables = (Dictionary<string, SqlTableSchema>)mismatchedArchiveSchema.Tables;
mismatchedArchiveTables["dbo.WayPointConnectionArchive"] = mismatchedArchiveTables["dbo.WayPointConnectionArchive"] with { ColumnDetails = mismatchedArchiveTables["dbo.WayPointConnectionArchive"].ColumnDetails!.Select(column => column.Name == "Name" ? column with { MaxLengthBytes = 127 } : column).ToArray() };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(mismatchedArchiveSchema), "An archive column incompatible with the source schema is rejected");
var missingAuditIndexSchema = PreparedSchemaReport();
((Dictionary<string, SqlTableSchema>)missingAuditIndexSchema.Tables)["dbo.WayPointConnectionAudit"] = missingAuditIndexSchema.Tables["dbo.WayPointConnectionAudit"] with { Indexes = [] };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(missingAuditIndexSchema), "Missing required audit indexes are rejected");
var requiredSupportColumns = new (string Table, string[] Columns)[]
{
    ("dbo.WayPointConnectionArchive", ["ArchiveId", "ArchiveBatchId", "ArchivedAt", "Operation", "Actor", "WayPointOptions"]),
    ("dbo.WayPointConnectionAudit", ["AuditId", "OperationId", "Operation", "ConnectionId", "ParentId", "OccurredAt", "Actor", "BeforeVersion", "AfterVersion", "ItemCount"]),
    ("dbo.WayPointSchemaVersion", ["Version", "InstalledAt", "InstalledBy"]),
    ("dbo.WayPointWorkspaceRevision", ["Id", "Revision"])
};
foreach (var (tableName, columns) in requiredSupportColumns)
foreach (var columnName in columns)
    Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(ChangeColumn(validPreparedSchema, tableName, columnName, _ => null)),
        $"Missing required support column {tableName}.{columnName} is rejected");
var missingArchivePrimaryKey = PreparedSchemaReport();
((Dictionary<string, SqlTableSchema>)missingArchivePrimaryKey.Tables)["dbo.WayPointConnectionArchive"] = missingArchivePrimaryKey.Tables["dbo.WayPointConnectionArchive"] with { Indexes = missingArchivePrimaryKey.Tables["dbo.WayPointConnectionArchive"].Indexes!.Where(index => !index.IsPrimaryKey).ToArray() };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(missingArchivePrimaryKey), "Missing archive identity key is rejected");
var missingVersionPrimaryKey = PreparedSchemaReport();
((Dictionary<string, SqlTableSchema>)missingVersionPrimaryKey.Tables)["dbo.WayPointSchemaVersion"] = missingVersionPrimaryKey.Tables["dbo.WayPointSchemaVersion"] with { Indexes = [] };
Check(!SqlWorkspaceSchemaManager.HasValidPreparedSchema(missingVersionPrimaryKey), "Missing schema version key is rejected");
Console.WriteLine("SQL metadata readiness acceptance and rejection cases passed.");
var cachedSqlCredentialSource = new SqlCredentialSource("RDP", "db.example.test", 3389, "operator", "database-password", "gateway-password", new RdpConnectionOptions(GatewayHost: "gateway.example.test"));
Check(SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, cachedSqlCredentialSource) &&
      !SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, cachedSqlCredentialSource with { Host = "changed.example.test" }) &&
      !SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, cachedSqlCredentialSource with { Port = 3390 }) &&
      !SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, cachedSqlCredentialSource with { Protocol = "SSH" }) &&
      !SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, cachedSqlCredentialSource with { Username = "changed-user" }) &&
      !SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, cachedSqlCredentialSource with { Password = "changed-password" }) &&
      !SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, cachedSqlCredentialSource with { GatewayPassword = "changed-gateway" }) &&
      !SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, cachedSqlCredentialSource with { RdpOptions = new RdpConnectionOptions(GatewayHost: "other-gateway.example.test") }) &&
      !SqlCredentialCachePolicy.ShouldRetain(cachedSqlCredentialSource, null),
    "SQL RDP credentials survive unrelated tree refreshes and are invalidated when their connection or credentials change");
Check(!SqlConnectionReader.HasRevisionChanged("12:A1", "12:A1") &&
      SqlConnectionReader.HasRevisionChanged("12:A1", "13:A2") &&
      SqlConnectionReader.HasRevisionChanged("12:A1", null),
    "SQL background revision polling reloads only when the rowversion/count token changes, with safe fallback when rowversion is unavailable");
Check(!SqlConnectionReader.ShouldReloadTree(false, "12:A1", "12:A1") &&
      SqlConnectionReader.ShouldReloadTree(false, "12:A1", "13:A2") &&
      SqlConnectionReader.ShouldReloadTree(true, "12:A1", "12:A1"),
    "SQL refresh retries a prior transient failure even when the revision token is unchanged");
var rdpEnvironment = RdpEnvironmentDiagnostics.Inspect();
Check(!string.IsNullOrWhiteSpace(rdpEnvironment.Windows) && !string.IsNullOrWhiteSpace(rdpEnvironment.Runtime) && !string.IsNullOrWhiteSpace(rdpEnvironment.ProcessArchitecture),
    "RDP environment diagnostics identify the Windows runtime without requiring a remote endpoint");
Check(rdpEnvironment.Checks.Any(check => check.Name == "Remote Desktop ActiveX registration") && rdpEnvironment.Checks.Any(check => check.Name == "Remote Desktop interop metadata" && check.Detail.Contains("embedded", StringComparison.OrdinalIgnoreCase)) && rdpEnvironment.Checks.Any(check => check.Name == "WPF and Windows Forms hosting"),
    "RDP environment diagnostics report the native control, embedded COM metadata and WPF host prerequisites");
var rdpSafeReport = rdpEnvironment.ToSafeReport();
Check(!rdpSafeReport.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase) && !rdpSafeReport.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase),
    "The copyable RDP diagnostic report excludes machine and user names");
Check(RdpDisconnectPollingPolicy.InitialDelayMilliseconds(disconnectEventsAvailable: true) == RdpDisconnectPollingPolicy.EventFallbackDelayMilliseconds &&
      RdpDisconnectPollingPolicy.InitialDelayMilliseconds(disconnectEventsAvailable: false) == 0 &&
      RdpDisconnectPollingPolicy.PollIntervalMilliseconds == 200,
    "RDP waits for disconnect events first and only polls immediately when events are unavailable");
static void ExpectReadOnly(Action action, string message)
{
    try { action(); throw new Exception(message); }
    catch (IOException) { }
}
static IEnumerable<ConnectionNode> FlattenNodes(IEnumerable<ConnectionNode> nodes) { foreach (var node in nodes) { yield return node; foreach (var child in FlattenNodes(node.Children)) yield return child; } }
static void EnsureSampleConnectionsForTest(WorkspaceViewModel workspace)
{
    if (workspace.AllRoots.Any()) return;
    var production = workspace.AddLocalToFolder("Production", "Folder", "", null);
    var windows = workspace.AddLocalToFolder("Windows servers", "Folder", "", production.Id);
    workspace.AddLocalToFolder("Application Server 01", "RDP", "app.example.test", windows.Id);
    workspace.AddLocalToFolder("Database Server 01", "RDP", "db.example.test", windows.Id);
    var linux = workspace.AddLocalToFolder("Linux servers", "Folder", "", production.Id);
    workspace.AddLocalToFolder("Gateway 01", "SSH", "gateway.example.test", linux.Id, 22, "vanta");
    workspace.AddLocalToFolder("Worker 01", "SSH", "worker.example.test", linux.Id, 22, "vanta");
    var staging = workspace.AddLocalToFolder("Staging", "Folder", "", null);
    workspace.AddLocalToFolder("Staging Desktop", "RDP", "staging.example.test", staging.Id);
    var infrastructure = workspace.AddLocalToFolder("Infrastructure", "Folder", "", null);
    workspace.AddLocalToFolder("Backup Server", "RDP", "backup.example.test", infrastructure.Id);
    workspace.AddLocalToFolder("Network Management", "HTTPS", "network.example.test", infrastructure.Id);
    workspace.SetExpandedRecursively(production.Id, true);
    workspace.SetExpandedRecursively(staging.Id, true);
    workspace.SetExpandedRecursively(infrastructure.Id, true);
}
static bool IsProtectedFile(string path) => File.ReadAllText(path).StartsWith("WAYPOINT-DPAPI-V1\n", StringComparison.Ordinal);
static void PatchZipEntryDeclaredLength(string archivePath, string entryName, uint declaredLength)
{
    byte[] bytes = File.ReadAllBytes(archivePath);
    const uint endOfCentralDirectorySignature = 0x06054b50;
    const uint centralDirectoryFileHeaderSignature = 0x02014b50;
    int eocdOffset = -1;
    for (int offset = bytes.Length - 22; offset >= Math.Max(0, bytes.Length - 22 - ushort.MaxValue); offset--)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4)) == endOfCentralDirectorySignature)
        {
            eocdOffset = offset;
            break;
        }
    }
    if (eocdOffset < 0) throw new InvalidDataException("The smoke ZIP fixture has no end-of-directory record.");
    int entryCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(eocdOffset + 10, 2));
    int cursor = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(eocdOffset + 16, 4)));
    for (int index = 0; index < entryCount; index++)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(cursor, 4)) != centralDirectoryFileHeaderSignature)
            throw new InvalidDataException("The smoke ZIP fixture has an invalid central directory.");
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(cursor + 28, 2));
        int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(cursor + 30, 2));
        int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(cursor + 32, 2));
        string name = Encoding.UTF8.GetString(bytes, cursor + 46, nameLength);
        if (string.Equals(name, entryName, StringComparison.Ordinal))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(cursor + 24, 4), declaredLength);
            File.WriteAllBytes(archivePath, bytes);
            return;
        }
        cursor = checked(cursor + 46 + nameLength + extraLength + commentLength);
    }
    throw new InvalidDataException($"The smoke ZIP fixture is missing {entryName}.");
}
var repositoryDirectory = new DirectoryInfo(AppContext.BaseDirectory);
while (repositoryDirectory is not null && !File.Exists(Path.Combine(repositoryDirectory.FullName, "WayPoint.slnx")))
    repositoryDirectory = repositoryDirectory.Parent;
Check(repositoryDirectory is not null, "Smoke tests can locate the application source root");
var projectVersion = XDocument.Load(Path.Combine(repositoryDirectory!.FullName, "src", "WayPoint.App", "WayPoint.App.csproj"))
    .Descendants("Version").First().Value;
Check(Version.TryParse(projectVersion, out var expectedVersion) &&
    typeof(WorkspaceViewModel).Assembly.GetName().Version is { } assemblyVersion &&
    assemblyVersion.Major == expectedVersion.Major && assemblyVersion.Minor == expectedVersion.Minor && assemblyVersion.Build == expectedVersion.Build,
    "Application assembly metadata matches the current project version");
static string EncryptMRemoteNgFixture(string plaintext, string rootPassword)
{
    byte[] iv = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
    byte[] keyInput = Encoding.UTF8.GetBytes(rootPassword);
    byte[] key;
    using (var md5 = MD5.Create()) key = md5.ComputeHash(keyInput);
    CryptographicOperations.ZeroMemory(keyInput);
    try
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        byte[] ciphertext = encryptor.TransformFinalBlock(Encoding.UTF8.GetBytes(plaintext), 0, Encoding.UTF8.GetByteCount(plaintext));
        return Convert.ToBase64String(iv.Concat(ciphertext).ToArray());
    }
    finally { CryptographicOperations.ZeroMemory(key); }
}
string cryptoProbe = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
string encryptedSqlCredential = MRemoteNgSqlCredentialCrypto.Encrypt(cryptoProbe, MRemoteNgSqlCredentialCrypto.DefaultRootKey);
Check(encryptedSqlCredential != cryptoProbe && MRemoteNgSqlCredentialCrypto.Decrypt(encryptedSqlCredential, MRemoteNgSqlCredentialCrypto.DefaultRootKey) == cryptoProbe,
    "SQL credential encryption round-trips with the mRemoteNG root-key format");
Check(MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey(MRemoteNgSqlCredentialCrypto.DefaultRootKey) &&
    !MRemoteNgSqlCredentialCrypto.IsPublicDefaultRootKey("private-test-root-key"),
    "WayPoint recognizes the public legacy root key while keeping Credential Manager storage policy distinct");
using var publicDefaultCrypto = MRemoteNgSqlCredentialCrypto.CreateWriteContext(MRemoteNgSqlCredentialCrypto.DefaultRootKey);
Guid publicDefaultCredentialId = Guid.NewGuid();
string publicDefaultCredential = MRemoteNgSqlCredentialCrypto.EncryptForNewCredential(
    cryptoProbe, MRemoteNgSqlCredentialCrypto.DefaultRootKey, publicDefaultCredentialId, "Password");
Check(SqlCredentialCryptoContext.IsRowBoundEnvelope(publicDefaultCredential) &&
    MRemoteNgSqlCredentialCrypto.Decrypt(publicDefaultCredential, MRemoteNgSqlCredentialCrypto.DefaultRootKey,
        publicDefaultCredentialId, "Password") == cryptoProbe,
    "New SQL credentials encrypt and round-trip with the existing public default key without requiring key rotation");
string privateRootKey = "private-test-root-key";
using var privateCrypto = MRemoteNgSqlCredentialCrypto.CreateWriteContext(privateRootKey);
Guid boundCredentialId = Guid.NewGuid();
string privateCredential = MRemoteNgSqlCredentialCrypto.EncryptForNewCredential(cryptoProbe, privateRootKey, boundCredentialId, "Password");
Check(SqlCredentialCryptoContext.IsRowBoundEnvelope(privateCredential) &&
    MRemoteNgSqlCredentialCrypto.Decrypt(privateCredential, privateRootKey, boundCredentialId, "Password") == cryptoProbe,
    "New SQL credential writes use a versioned row-bound authenticated envelope and round-trip with the private root key");
string modifiedPrivateCredential = privateCredential[..(SqlCredentialCryptoContext.RowBoundEnvelopePrefix.Length + 2)] +
    (privateCredential[SqlCredentialCryptoContext.RowBoundEnvelopePrefix.Length + 2] == 'A' ? 'B' : 'A') + privateCredential[(SqlCredentialCryptoContext.RowBoundEnvelopePrefix.Length + 3)..];
try
{
    MRemoteNgSqlCredentialCrypto.Decrypt(modifiedPrivateCredential, privateRootKey, boundCredentialId, "Password");
    throw new Exception("A modified authenticated SQL credential was accepted");
}
catch (CryptographicException) { }
Guid otherBoundCredentialId = Guid.NewGuid();
string rowBoundCredential = privateCrypto.EncryptForConnection(cryptoProbe, boundCredentialId, "Password");
Check(SqlCredentialCryptoContext.IsRowBoundEnvelope(rowBoundCredential) &&
    privateCrypto.DecryptForConnection(rowBoundCredential, boundCredentialId, "Password") == cryptoProbe,
    "New authenticated SQL envelopes decrypt only with their bound connection identity and purpose");
// Credentials are scoped by the root key, connection ID and purpose. A second
// SQL profile using the same root key can therefore replay the same row-bound
// ciphertext when IDs collide; this is an accepted trust-domain boundary, not
// a security guarantee between databases.
using var sameKeyOtherProfileCrypto = new SqlCredentialCryptoContext(privateRootKey);
Check(sameKeyOtherProfileCrypto.DecryptForConnection(rowBoundCredential, boundCredentialId, "Password") == cryptoProbe,
    "A same-root-key SQL profile can restore same-ID, same-purpose ciphertext (accepted trust-domain boundary)");
using var differentRootKeyCrypto = new SqlCredentialCryptoContext("different-private-root-key");
try
{
    differentRootKeyCrypto.DecryptForConnection(rowBoundCredential, boundCredentialId, "Password");
    throw new Exception("A row-bound SQL credential was accepted under a different root key");
}
catch (CryptographicException) { }
try
{
    privateCrypto.DecryptForConnection(rowBoundCredential, otherBoundCredentialId, "Password");
    throw new Exception("A row-bound SQL credential was accepted under another connection identifier");
}
catch (CryptographicException) { }
try
{
    privateCrypto.DecryptForConnection(rowBoundCredential, boundCredentialId, "RDGatewayPassword");
    throw new Exception("A row-bound SQL credential was accepted under another column purpose");
}
catch (CryptographicException) { }
const string rotatedRootKey = "rotated-waypoint-test-root-key-32chars";
using var rotatedCrypto = new SqlCredentialCryptoContext(rotatedRootKey);
Guid rotationConnectionId = Guid.NewGuid();
var rotationInput = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
{
    ["Password"] = MRemoteNgSqlCredentialCrypto.Encrypt("legacy-session-secret", privateRootKey),
    ["RDGatewayPassword"] = privateCrypto.Encrypt("waypoint-gateway-secret", "RDGatewayPassword"),
    ["VNCProxyPassword"] = privateCrypto.EncryptForConnection("row-bound-vnc-secret", rotationConnectionId, "VNCProxyPassword")
};
var rotatedValues = SqlCredentialRotationService.Reencrypt(rotationInput, rotationConnectionId, privateCrypto, privateRootKey, rotatedCrypto)!;
Check(rotatedValues.Values.All(SqlCredentialCryptoContext.IsRowBoundEnvelope) &&
    rotatedCrypto.DecryptForConnection(rotatedValues["Password"]!, rotationConnectionId, "Password") == "legacy-session-secret" &&
    rotatedCrypto.DecryptForConnection(rotatedValues["RDGatewayPassword"]!, rotationConnectionId, "RDGatewayPassword") == "waypoint-gateway-secret" &&
    rotatedCrypto.DecryptForConnection(rotatedValues["VNCProxyPassword"]!, rotationConnectionId, "VNCProxyPassword") == "row-bound-vnc-secret" &&
    rotatedValues.Values.All(value => value is not null && !value.Contains("secret", StringComparison.Ordinal)),
    "Credential rotation converts legacy, WPAGE1 and row-bound envelopes to the new key without exposing plaintext in the update set");
Check(SqlCredentialRotationService.Reencrypt(new Dictionary<string, string?> { ["Password"] = "", ["RDGatewayPassword"] = null, ["VNCProxyPassword"] = "" },
    rotationConnectionId, privateCrypto, privateRootKey, rotatedCrypto) is null,
    "Credential rotation leaves rows without stored credentials unchanged");
var credentialWriter = new SqlConnectionWriter(new SqlServerProfile("localhost", "crypto_fixture", true), mRemoteRootPassword: privateRootKey);
var writeCredentialNode = new ConnectionNode { Name = "Authenticated credential fixture", Protocol = "SSH", Host = "ssh.test" };
var writeCredentialValues = credentialWriter.GetValues(writeCredentialNode, null, 0, includeCredentialColumns: true,
    credentialInput: new SqlCredentialWriteInput(cryptoProbe, null));
string writerEncryptedCredential = (string)writeCredentialValues["Password"]!;
Check(SqlCredentialCryptoContext.IsAuthenticatedEnvelope(writerEncryptedCredential) &&
    SqlCredentialCryptoContext.IsRowBoundEnvelope(writerEncryptedCredential) &&
    privateCrypto.DecryptForConnection(writerEncryptedCredential, writeCredentialNode.Id, "Password") == cryptoProbe,
    "SQL writer emits row-bound authenticated credentials and never puts the submitted password in its write values");
var warnAuthenticationValues = credentialWriter.GetValues(new ConnectionNode
{
    Name = "RDP authentication policy fixture", Protocol = "RDP", Host = "rdp.test",
    RdpOptions = new RdpConnectionOptions(ServerAuthenticationLevel: RdpServerAuthenticationLevel.Warn)
}, null, 0, includeCredentialColumns: true);
Check(Equals(warnAuthenticationValues["RDPAuthenticationLevel"], "Warn"),
    "SQL writer stores the selected legacy-compatible RDP server authentication level");
var splitAudioInheritanceNode = new ConnectionNode
{
    Name = "Split audio inheritance fixture", Protocol = "RDP", Host = "rdp.test",
    InheritRdpOptions = false, InheritRdpAudioOutput = true, InheritRdpMicrophone = false
};
var splitAudioInheritanceValues = credentialWriter.GetValues(splitAudioInheritanceNode, null, 0, includeCredentialColumns: false, omitCredentialColumns: true);
Check(Equals(splitAudioInheritanceValues["InheritRedirectSound"], true) && Equals(splitAudioInheritanceValues["InheritRedirectAudioCapture"], false),
    "SQL writer stores audio output and microphone inheritance flags independently");
int lowCredentialLength = 0, highCredentialLength = SqlConnectionReader.MaximumTextFieldCharacters;
while (lowCredentialLength < highCredentialLength)
{
    int middle = lowCredentialLength + (highCredentialLength - lowCredentialLength + 1) / 2;
    if (privateCrypto.Encrypt(new string('p', middle)).Length <= SqlConnectionReader.MaximumTextFieldCharacters)
        lowCredentialLength = middle;
    else highCredentialLength = middle - 1;
}
string maximumReadableCiphertext = privateCrypto.Encrypt(new string('p', lowCredentialLength));
Check(maximumReadableCiphertext.Length <= SqlConnectionReader.MaximumTextFieldCharacters &&
    privateCrypto.Encrypt(new string('p', lowCredentialLength + 1)).Length > SqlConnectionReader.MaximumTextFieldCharacters,
    "An authenticated SQL password reaches the reader's ciphertext boundary and the next value exceeds it");
SqlConnectionWriter.ValidateReadFieldLimits(new Dictionary<string, object?> { ["Password"] = maximumReadableCiphertext });
string oversizedReadableCiphertext = privateCrypto.Encrypt(new string('p', lowCredentialLength + 1));
try
{
    SqlConnectionWriter.ValidateReadFieldLimits(new Dictionary<string, object?> { ["Password"] = oversizedReadableCiphertext });
    throw new Exception("A SQL credential envelope beyond the bounded reader size was accepted");
}
catch (InvalidDataException ex) when (ex.Message.Contains("supported SQL read size", StringComparison.Ordinal)) { }
var defaultCredentialWriter = new SqlConnectionWriter(new SqlServerProfile("localhost", "crypto_fixture", true),
    mRemoteRootPassword: MRemoteNgSqlCredentialCrypto.DefaultRootKey);
var defaultWriteNode = new ConnectionNode { Name = "Default-key credential fixture", Protocol = "SSH", Host = "ssh-default.test" };
var defaultWriteValues = defaultCredentialWriter.GetValues(defaultWriteNode, null, 0, includeCredentialColumns: true,
    credentialInput: new SqlCredentialWriteInput(cryptoProbe, null));
string defaultWriterEnvelope = (string)defaultWriteValues["Password"]!;
Check(SqlCredentialCryptoContext.IsRowBoundEnvelope(defaultWriterEnvelope) &&
    MRemoteNgSqlCredentialCrypto.Decrypt(defaultWriterEnvelope, MRemoteNgSqlCredentialCrypto.DefaultRootKey,
        defaultWriteNode.Id, "Password") == cryptoProbe,
    "SQL writer accepts the database's existing default key for encrypted credential writes");
static async Task<byte[]> ReadExactlyAsync(Stream stream, int count, CancellationToken cancellationToken)
{
    var result = new byte[count];
    int offset = 0;
    while (offset < count)
    {
        int read = await stream.ReadAsync(result.AsMemory(offset), cancellationToken);
        if (read == 0) throw new EndOfStreamException("The local mock Telnet peer closed early.");
        offset += read;
    }
    return result;
}
static byte[] CreateRfbServerInit(ushort width, ushort height)
{
    var serverInit = new byte[28];
    BinaryPrimitives.WriteUInt16BigEndian(serverInit.AsSpan(0, 2), width);
    BinaryPrimitives.WriteUInt16BigEndian(serverInit.AsSpan(2, 2), height);
    byte[] pixelFormat = [32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0];
    pixelFormat.CopyTo(serverInit, 4);
    BinaryPrimitives.WriteUInt32BigEndian(serverInit.AsSpan(20, 4), 4);
    Encoding.ASCII.GetBytes("Test").CopyTo(serverInit, 24);
    return serverInit;
}
static async Task SendRfbServerInitAsync(NetworkStream stream, ushort width, ushort height, CancellationToken cancellationToken)
{
    await stream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"), cancellationToken);
    Check(Encoding.ASCII.GetString(await ReadExactlyAsync(stream, 12, cancellationToken)) == "RFB 003.008\n",
        "VNC client offers the RFB version in the guarded local handshake");
    await stream.WriteAsync(new byte[] { 1, 1 }, cancellationToken);
    Check((await ReadExactlyAsync(stream, 1, cancellationToken))[0] == 1,
        "VNC client selects the mock server's supported security method");
    await stream.WriteAsync(new byte[] { 0, 0, 0, 0 }, cancellationToken);
    Check((await ReadExactlyAsync(stream, 1, cancellationToken))[0] == 1,
        "VNC client requests shared desktop access in the guarded local handshake");
    await stream.WriteAsync(CreateRfbServerInit(width, height), cancellationToken);
}
static async Task DrainVncPeerUntilCloseAsync(NetworkStream stream, CancellationToken cancellationToken)
{
    var buffer = new byte[512];
    try
    {
        while (await stream.ReadAsync(buffer.AsMemory(), cancellationToken) != 0) { }
    }
    catch (IOException)
    {
        // The VNC client may abort the stream with a TCP reset after rejecting
        // the malformed peer; that is a closed socket for this cleanup probe.
    }
}
static byte[] CreateRfbRectangleUpdate(ushort x, ushort y, ushort width, ushort height, uint encoding = 0)
{
    byte[] update = new byte[16];
    update[0] = 0; // FramebufferUpdate
    BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(2, 2), 1);
    BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(4, 2), x);
    BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(6, 2), y);
    BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(8, 2), width);
    BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(10, 2), height);
    BinaryPrimitives.WriteUInt32BigEndian(update.AsSpan(12, 4), encoding);
    return update;
}
static async Task VerifyOversizedVncServerInitRejectedAsync(ushort width, ushort height)
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var peerClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task peer = Task.Run(async () =>
    {
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = client.GetStream();
        await SendRfbServerInitAsync(stream, width, height, timeout.Token);
        await DrainVncPeerUntilCloseAsync(stream, timeout.Token);
        peerClosed.TrySetResult();
    }, timeout.Token);
    try
    {
        using var session = new VncSession(new VncClient());
        try
        {
            await session.ConnectAsync("127.0.0.1", port, "", timeout.Token);
            throw new Exception("VNC accepted a framebuffer whose area exceeds its declared pixel limit");
        }
        catch (VncException ex) when (ex.Reason == VncFailureReason.SanityCheckFailed) { }
        await peer.WaitAsync(TimeSpan.FromSeconds(3));
        Check(peerClosed.Task.IsCompletedSuccessfully,
            "VNC closes a loopback peer after rejecting an oversized ServerInit framebuffer");
    }
    finally { listener.Stop(); }
}
static async Task VerifyInvalidVncRectangleRejectedAsync(ushort x, ushort y, ushort width, ushort height, uint encoding, string caseName)
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var updateSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var peerClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task peer = Task.Run(async () =>
    {
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = client.GetStream();
        await SendRfbServerInitAsync(stream, 2, 2, timeout.Token);
        await stream.WriteAsync(CreateRfbRectangleUpdate(x, y, width, height, encoding), timeout.Token);
        updateSent.TrySetResult();
        await DrainVncPeerUntilCloseAsync(stream, timeout.Token);
        peerClosed.TrySetResult();
    }, timeout.Token);
    try
    {
        using var session = new VncSession(new VncClient());
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += () => disconnected.TrySetResult();
        await session.ConnectAsync("127.0.0.1", port, "", timeout.Token);
        await updateSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await peer.WaitAsync(TimeSpan.FromSeconds(3));
        Check(peerClosed.Task.IsCompletedSuccessfully,
            $"VNC rejects {caseName} before waiting for the raw pixel body or retaining the connection");
    }
    finally { listener.Stop(); }
}
static double Luminance(string hex)
{
    string value = hex.TrimStart('#');
    if (value.Length == 8) value = value[2..];
    static double Linear(string channel)
    {
        double component = Convert.ToInt32(channel, 16) / 255d;
        return component <= 0.04045 ? component / 12.92 : Math.Pow((component + 0.055) / 1.055, 2.4);
    }
    return 0.2126 * Linear(value[..2]) + 0.7152 * Linear(value.Substring(2, 2)) + 0.0722 * Linear(value.Substring(4, 2));
}
static double ContrastRatio(string first, string second)
{
    double a = Luminance(first), b = Luminance(second);
    return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
}
static string Composite(string foreground, string background, double opacity)
{
    string fg = foreground.TrimStart('#'), bg = background.TrimStart('#');
    if (fg.Length == 8) fg = fg[2..];
    if (bg.Length == 8) bg = bg[2..];
    int Blend(int offset) => (int)Math.Round(Convert.ToInt32(fg.Substring(offset, 2), 16) * opacity + Convert.ToInt32(bg.Substring(offset, 2), 16) * (1 - opacity));
    return $"#{Blend(0):X2}{Blend(2):X2}{Blend(4):X2}";
}
foreach (bool lightTheme in new[] { false, true })
{
    string textColor = ThemePalette.GetTextHex(lightTheme);
    string mutedColor = ThemePalette.GetMutedTextHex(lightTheme);
    string[] surfaces = lightTheme
        ? ["#FFF0F4FA", Composite("#FFFBFDFF", "#FFF0F4FA", 0xEA / 255d), "#FFFFFFFF", "#FFF9FBFE", "#FFF1F5FA", "#FFF3F7FB"]
        : ["#FF0D1522", Composite("#FF192435", "#FF0D1522", 0xE6 / 255d), "#FF202E43", "#FF182438", "#FF111B2A", "#FF14243A"];
    foreach (string surface in surfaces)
    {
        Check(ContrastRatio(textColor, surface) >= 4.5, $"Primary {(lightTheme ? "light" : "dark")} theme text meets 4.5:1 contrast on {surface}");
        Check(ContrastRatio(mutedColor, surface) >= 4.5, $"Muted {(lightTheme ? "light" : "dark")} theme text meets 4.5:1 contrast on {surface}");
    }
}
foreach (string accentName in new[] { "Cyan", "Blue", "Violet", "Emerald" })
foreach (bool lightTheme in new[] { false, true })
{
    string accent = ThemePalette.GetAccentHex(accentName, lightTheme);
    string[] surfaces = lightTheme ? ["#FFFFFFFF", "#FFF0F4FA"] : ["#FF192435", "#FF202E43", "#FF111B2A"];
    foreach (string surface in surfaces)
    {
        string tinted = Composite(accent, surface, 0.2);
        Check(ContrastRatio(accent, tinted) >= 4.5, $"The {accentName} {(lightTheme ? "light" : "dark")} accent keeps small labels accessible over its selected badge surface");
    }
}
Check(WorkspacePaths.ResolveRoot("C:\\Isolated", "C:\\Saved", "C:\\Default") == "C:\\Isolated" && WorkspacePaths.ResolveRoot(null, "C:\\Saved", "C:\\Default") == "C:\\Saved", "Explicit environment workspace overrides take precedence over the saved workspace");
var httpsAddress = WebConnectionUriBuilder.Build("HTTPS", "portal.example.test/admin", 443);
Check(httpsAddress.Scheme == "https" && httpsAddress.Host == "portal.example.test" && httpsAddress.AbsolutePath == "/admin" && httpsAddress.IsDefaultPort, "HTTPS browser connections use the selected secure scheme and preserve a path");
var customWebPort = WebConnectionUriBuilder.Build("HTTP", "http://localhost:9000/health?detail=1", 18080);
Check(customWebPort.Scheme == "http" && customWebPort.Port == 18080 && customWebPort.AbsolutePath == "/health" && customWebPort.Query == "?detail=1", "Web connection port settings override embedded ports while preserving paths and queries");
var ipv6WebAddress = WebConnectionUriBuilder.Build("HTTP", "::1", 8080);
Check(ipv6WebAddress.Host == "[::1]" && ipv6WebAddress.Port == 8080, "Browser connections accept unbracketed IPv6 host values");
try { _ = WebConnectionUriBuilder.Build("HTTPS", "http://portal.example.test", 443); throw new Exception("An HTTP address was accepted for an HTTPS connection"); }
catch (ArgumentException) { }
string embeddedCredentialUrl = $"https://{Guid.NewGuid():N}:{Guid.NewGuid():N}@portal.example.test";
try { _ = WebConnectionUriBuilder.Build("HTTPS", embeddedCredentialUrl, 443); throw new Exception("Embedded website credentials were accepted"); }
catch (ArgumentException) { }
try { _ = WebConnectionUriBuilder.Build("file", "C:/Windows", 443); throw new Exception("A non-web protocol was accepted by the browser URL builder"); }
catch (ArgumentException) { }
var telnetListener = new TcpListener(IPAddress.Loopback, 0);
telnetListener.Start();
int telnetPort = ((IPEndPoint)telnetListener.LocalEndpoint).Port;
using var telnetPeerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
string telnetAdapterStore = Path.Combine(Path.GetTempPath(), "WayPointTests", Guid.NewGuid().ToString("N"), "connections.json");
var telnetWorkspace = new WorkspaceViewModel(telnetAdapterStore);
var telnetConnection = new ConnectionNode { Name = "Loopback Telnet", Protocol = "TELNET", Host = "127.0.0.1", Port = telnetPort };
var telnetOutputReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var telnetNegotiationReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var telnetPeer = Task.Run(async () =>
{
    using var peer = await telnetListener.AcceptTcpClientAsync(telnetPeerTimeout.Token);
    using var peerStream = peer.GetStream();
    byte[] initialNegotiation = await ReadExactlyAsync(peerStream, 9, telnetPeerTimeout.Token);
    Check(initialNegotiation.SequenceEqual(new byte[] { 255, 253, 3, 255, 251, 24, 255, 251, 31 }),
        "Telnet starts with suppress-go-ahead, terminal-type, and window-size negotiation");
    await peerStream.WriteAsync(new byte[]
    {
        255, 251, 1,             // WILL ECHO, accepted with DO
        255, 253, 24,            // DO TERMINAL-TYPE, already offered with WILL
        255, 251, 1,             // duplicate WILL ECHO must not trigger another reply
        255, 253, 24,            // duplicate DO TERMINAL-TYPE must not trigger another reply
        255, 250, 24, 1, 255, 240 // request terminal type after negotiation
    }, telnetPeerTimeout.Token);
    byte[] negotiationReply = await ReadExactlyAsync(peerStream, 23, telnetPeerTimeout.Token);
    var expectedTelnetReply = new byte[] { 255, 253, 1, 255, 250, 24, 0 }
        .Concat(Encoding.ASCII.GetBytes("xterm-256color"))
        .Concat(new byte[] { 255, 240 }).ToArray();
    Check(negotiationReply.SequenceEqual(expectedTelnetReply), "Telnet accepts offered options once and does not echo duplicate option negotiations");
    telnetNegotiationReady.TrySetResult();
    byte[] command = await ReadExactlyAsync(peerStream, 6, telnetPeerTimeout.Token);
    Check(Encoding.ASCII.GetString(command) == "help\r\n", "Telnet terminal input uses CR-LF line endings");
    await peerStream.WriteAsync(Encoding.UTF8.GetBytes("Welcome from local mock\r\n"), telnetPeerTimeout.Token);
}, telnetPeerTimeout.Token);
using (var telnet = await TelnetSession.ConnectAsync("127.0.0.1", telnetPort, telnetPeerTimeout.Token))
{
    telnetWorkspace.AddTelnetSession(telnetConnection, telnet, "127.0.0.1", telnetPort);
    var telnetTab = telnetWorkspace.Sessions.Single();
    telnetTab.PropertyChanged += (_, args) =>
    {
        if (args.PropertyName == nameof(ConnectionSession.TerminalOutput) && telnetTab.TerminalOutput.Contains("Welcome from local mock", StringComparison.Ordinal))
            telnetOutputReceived.TrySetResult();
    };
    await telnetNegotiationReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await telnetWorkspace.SendTerminalInputAsync(telnetTab, "help");
    await telnetPeer.WaitAsync(TimeSpan.FromSeconds(3));
    await telnetOutputReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Check(telnetTab.TerminalOutput.Contains("Welcome from local mock", StringComparison.Ordinal), "Protocol session adapter dispatches Telnet output into the session tab");
}
telnetListener.Stop();
var closedTelnetTab = telnetWorkspace.Sessions.Single();
telnetWorkspace.CloseSession(closedTelnetTab);
Check(telnetWorkspace.Sessions.Count == 0 && telnetWorkspace.SessionCount == "0 sessions", "Protocol session adapter integrates with session removal and count updates");
Directory.Delete(Path.GetDirectoryName(telnetAdapterStore)!, recursive: true);
Check(true, "Telnet transport interoperates with an isolated loopback mock server");
const string sshSplitUtf8Text = "Shell 🚀 prompt";
byte[] sshSplitUtf8Bytes = Encoding.UTF8.GetBytes(sshSplitUtf8Text);
int sshSplitUtf8Offset = Encoding.UTF8.GetByteCount("Shell ") + 2;
var sshOutputDecoder = new SshOutputDecoder();
byte[] sshOutputChunkA = sshSplitUtf8Bytes[..sshSplitUtf8Offset];
byte[] sshOutputChunkB = sshSplitUtf8Bytes[sshSplitUtf8Offset..];
string sshDecodedText = sshOutputDecoder.Decode(sshOutputChunkA, sshOutputChunkA.Length) +
    sshOutputDecoder.Decode(sshOutputChunkB, sshOutputChunkB.Length) +
    sshOutputDecoder.Decode(Array.Empty<byte>(), 0, flush: true);
Check(sshDecodedText == sshSplitUtf8Text, "SSH UTF-8 decoding preserves a scalar split across shell read chunks and flushes on EOF");
var immediateBannerListener = new TcpListener(IPAddress.Loopback, 0);
immediateBannerListener.Start();
int immediateBannerPort = ((IPEndPoint)immediateBannerListener.LocalEndpoint).Port;
using var immediateBannerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
var immediateBannerSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var immediateBannerPeer = Task.Run(async () =>
{
    using var peer = await immediateBannerListener.AcceptTcpClientAsync(immediateBannerTimeout.Token);
    using var peerStream = peer.GetStream();
    await peerStream.WriteAsync(Encoding.UTF8.GetBytes("Immediate Telnet banner\r\n"), immediateBannerTimeout.Token);
    immediateBannerSent.TrySetResult();
    _ = await ReadExactlyAsync(peerStream, 9, immediateBannerTimeout.Token);
    byte[] probe = new byte[1];
    while (await peerStream.ReadAsync(probe, immediateBannerTimeout.Token) > 0) { }
}, immediateBannerTimeout.Token);
TelnetSession? immediateBannerSession = null;
var immediateBannerReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
try
{
    immediateBannerSession = await TelnetSession.ConnectAsync("127.0.0.1", immediateBannerPort, immediateBannerTimeout.Token);
    await immediateBannerSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
    immediateBannerSession.OutputReceived += text =>
    {
        if (text.Contains("Immediate Telnet banner", StringComparison.Ordinal)) immediateBannerReceived.TrySetResult();
    };
    await immediateBannerReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Check(true, "A Telnet banner sent before the output subscription is delivered after subscription starts the reader");
}
finally
{
    immediateBannerSession?.Dispose();
    immediateBannerListener.Stop();
    immediateBannerTimeout.Cancel();
    try { await immediateBannerPeer.WaitAsync(TimeSpan.FromSeconds(1)); } catch (Exception) { }
}
var malformedTelnetListener = new TcpListener(IPAddress.Loopback, 0);
malformedTelnetListener.Start();
int malformedTelnetPort = ((IPEndPoint)malformedTelnetListener.LocalEndpoint).Port;
using var malformedTelnetTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
var sendMalformedTelnetFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var malformedTelnetPeerSawClose = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var malformedTelnetPeer = Task.Run(async () =>
{
    using var peer = await malformedTelnetListener.AcceptTcpClientAsync(malformedTelnetTimeout.Token);
    using var peerStream = peer.GetStream();
    _ = await ReadExactlyAsync(peerStream, 9, malformedTelnetTimeout.Token);
    await sendMalformedTelnetFrame.Task.WaitAsync(malformedTelnetTimeout.Token);
    byte[] oversizedFrame = new byte[3 + 4097];
    oversizedFrame[0] = 255; oversizedFrame[1] = 250; oversizedFrame[2] = 24;
    Array.Fill(oversizedFrame, (byte)'x', 3, oversizedFrame.Length - 3);
    await peerStream.WriteAsync(oversizedFrame, malformedTelnetTimeout.Token);
    byte[] probe = new byte[1];
    malformedTelnetPeerSawClose.TrySetResult(await peerStream.ReadAsync(probe, malformedTelnetTimeout.Token) == 0);
}, malformedTelnetTimeout.Token);
TelnetSession? malformedSession = null;
try
{
    malformedSession = await TelnetSession.ConnectAsync("127.0.0.1", malformedTelnetPort, malformedTelnetTimeout.Token);
    var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int disconnectNotifications = 0;
    malformedSession.Disconnected += () => { Interlocked.Increment(ref disconnectNotifications); disconnected.TrySetResult(); };
    malformedSession.OutputReceived += static _ => { };
    sendMalformedTelnetFrame.TrySetResult();
    await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await malformedTelnetPeerSawClose.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await malformedTelnetPeer.WaitAsync(TimeSpan.FromSeconds(1));
    await Task.Delay(50);
    Check(!malformedSession.IsConnected && disconnectNotifications == 1, "Telnet disconnects exactly once after an oversized negotiation frame");
    Check(malformedTelnetPeerSawClose.Task.Result, "Telnet protocol termination closes the peer socket before session Dispose");
}
finally
{
    malformedSession?.Dispose();
    malformedTelnetListener.Stop();
    malformedTelnetTimeout.Cancel();
    try { await malformedTelnetPeer.WaitAsync(TimeSpan.FromSeconds(1)); } catch (Exception) { }
}
var stalledTelnetListener = new TcpListener(IPAddress.Loopback, 0);
stalledTelnetListener.Start();
int stalledTelnetPort = ((IPEndPoint)stalledTelnetListener.LocalEndpoint).Port;
using var stalledTelnetTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
var stalledTelnetPeer = Task.Run(async () =>
{
    using var peer = await stalledTelnetListener.AcceptTcpClientAsync(stalledTelnetTimeout.Token);
    using var peerStream = peer.GetStream();
    _ = await ReadExactlyAsync(peerStream, 9, stalledTelnetTimeout.Token);
    await peerStream.WriteAsync(new byte[] { 255, 250, 24, 1 }, stalledTelnetTimeout.Token);
    byte[] closed = new byte[1];
    Check(await peerStream.ReadAsync(closed, stalledTelnetTimeout.Token) == 0, "Telnet closes the peer socket after an incomplete subnegotiation times out");
}, stalledTelnetTimeout.Token);
using (var stalledSession = await TelnetSession.ConnectAsync("127.0.0.1", stalledTelnetPort, stalledTelnetTimeout.Token))
{
    var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int disconnectNotifications = 0;
    stalledSession.Disconnected += () => { Interlocked.Increment(ref disconnectNotifications); disconnected.TrySetResult(); };
    stalledSession.OutputReceived += static _ => { };
    await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(12));
    await Task.Delay(50);
    Check(!stalledSession.IsConnected && disconnectNotifications == 1, "Telnet disconnects exactly once when a subnegotiation frame exceeds its absolute deadline");
}
await stalledTelnetPeer.WaitAsync(TimeSpan.FromSeconds(2));
stalledTelnetListener.Stop();
for (int vncIteration = 0; vncIteration < 20; vncIteration++)
{
var vncListener = new TcpListener(IPAddress.Loopback, 0);
vncListener.Start();
int vncPort = ((IPEndPoint)vncListener.LocalEndpoint).Port;
using var vncPeerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
var vncHandshakeComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
bool peerClosesVnc = vncIteration % 2 == 0;
bool peerObservedClientClose = false;
var vncDisconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var vncPeer = Task.Run(async () =>
{
    using var peer = await vncListener.AcceptTcpClientAsync(vncPeerTimeout.Token);
    using var peerStream = peer.GetStream();
    await peerStream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"), vncPeerTimeout.Token);
    byte[] clientVersion = await ReadExactlyAsync(peerStream, 12, vncPeerTimeout.Token);
    Check(Encoding.ASCII.GetString(clientVersion) == "RFB 003.008\n", "VNC negotiates RFB version 3.8");
    await peerStream.WriteAsync(new byte[] { 1, 1 }, vncPeerTimeout.Token); // One supported security type: None.
    byte[] securityChoice = await ReadExactlyAsync(peerStream, 1, vncPeerTimeout.Token);
    Check(securityChoice[0] == 1, "VNC client selects the offered security type");
    await peerStream.WriteAsync(new byte[] { 0, 0, 0, 0 }, vncPeerTimeout.Token);
    byte[] sharedDesktop = await ReadExactlyAsync(peerStream, 1, vncPeerTimeout.Token);
    Check(sharedDesktop[0] == 1, "VNC client requests shared desktop access");
    byte[] serverInit = [0, 2, 0, 2, 8, 8, 0, 1, 0, 7, 0, 7, 0, 3, 0, 3, 6, 0, 0, 0, 0, 0, 0, 4, (byte)'M', (byte)'o', (byte)'c', (byte)'k'];
    await peerStream.WriteAsync(serverInit, vncPeerTimeout.Token);
    vncHandshakeComplete.TrySetResult();
    if (peerClosesVnc) return;
    byte[] buffer = new byte[512];
    while (await peerStream.ReadAsync(buffer, vncPeerTimeout.Token) != 0) { }
    peerObservedClientClose = true;
}, vncPeerTimeout.Token);
using (var vnc = new VncSession(new VncClient()))
{
    vnc.Disconnected += () => vncDisconnected.TrySetResult();
    await vnc.ConnectAsync("127.0.0.1", vncPort, "", vncPeerTimeout.Token);
    Check(vnc.IsConnected, "VNC session becomes live after an RFB server-init handshake");
    await vncHandshakeComplete.Task.WaitAsync(TimeSpan.FromSeconds(3));
    if (peerClosesVnc) await vncDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
}
await vncPeer.WaitAsync(TimeSpan.FromSeconds(3));
if (!peerClosesVnc) Check(peerObservedClientClose, "Disposing a connected VNC session closes the receiver stream and peer socket");
if (!peerClosesVnc) Check(!vncDisconnected.Task.IsCompleted, "Disposing a connected VNC session does not raise a late remote-disconnect notification");
vncListener.Stop();
Check(true, "VNC client connects and disconnects against an isolated loopback mock server");
}
const ushort oversizedFramebufferWidth = 4096;
int oversizedFramebufferHeightValue = VncFramebuffer.MaximumPixelCount / oversizedFramebufferWidth + 1;
Check(oversizedFramebufferHeightValue <= ushort.MaxValue &&
      (long)oversizedFramebufferWidth * oversizedFramebufferHeightValue > VncFramebuffer.MaximumPixelCount,
    "The VNC handshake regression fixture exceeds the declared pixel ceiling without overflowing RFB dimensions");
await VerifyOversizedVncServerInitRejectedAsync(oversizedFramebufferWidth, checked((ushort)oversizedFramebufferHeightValue));
Check(true, "VNC rejects a ServerInit framebuffer just beyond the pixel ceiling before allocating it");
await VerifyInvalidVncRectangleRejectedAsync(0, 0, oversizedFramebufferWidth, checked((ushort)oversizedFramebufferHeightValue), 0, "oversized raw rectangle");
await VerifyInvalidVncRectangleRejectedAsync(1, 0, 2, 1, 0, "out-of-bounds raw rectangle");
await VerifyInvalidVncRectangleRejectedAsync(0, 0, oversizedFramebufferWidth, checked((ushort)oversizedFramebufferHeightValue),
    unchecked((uint)-223), "oversized pseudo-desktop resize");
var compressedAppendGuard = typeof(VncClient).GetMethod("ValidateCompressedStreamAppendLength",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
var compressedAppendCapField = typeof(VncClient).GetField("MaximumPendingCompressedStreamBytes",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
if (compressedAppendGuard is null || compressedAppendCapField is null)
    throw new Exception("The VNC compressed-stream append guard is missing.");
int compressedAppendCap = (int)compressedAppendCapField.GetRawConstantValue()!;
Check((int)compressedAppendGuard!.Invoke(null, [((long)compressedAppendCap) - 1, 1])! == compressedAppendCap,
    "The VNC compressed-stream append guard allows exactly the configured buffer ceiling");
foreach ((long CurrentLength, int AppendLength) overLimitAppend in new[]
         { ((long)compressedAppendCap, 1), (0L, -1), (-1L, 0), (long.MaxValue, 1) })
{
    try
    {
        compressedAppendGuard.Invoke(null, [overLimitAppend.CurrentLength, overLimitAppend.AppendLength]);
        throw new Exception($"The VNC compressed-stream append guard accepted ({overLimitAppend.CurrentLength}, {overLimitAppend.AppendLength})");
    }
    catch (System.Reflection.TargetInvocationException ex) when
        (ex.InnerException is VncException { Reason: VncFailureReason.SanityCheckFailed }) { }
}
Check(true, "The VNC compressed-stream guard rejects over-limit, negative, and overflowing append lengths");
var cancellationListener = new TcpListener(IPAddress.Loopback, 0);
cancellationListener.Start();
int cancellationPort = ((IPEndPoint)cancellationListener.LocalEndpoint).Port;
var cancellationAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var cancellationPeer = Task.Run(async () =>
{
    using var peer = await cancellationListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
    cancellationAccepted.TrySetResult();
    var bytes = new byte[32];
    try { while (await peer.GetStream().ReadAsync(bytes).ConfigureAwait(false) != 0) { } }
    catch (IOException) { }
});
using (var canceledVnc = new VncSession(new VncClient()))
using (var cancellation = new CancellationTokenSource())
{
    var connect = canceledVnc.ConnectAsync("127.0.0.1", cancellationPort, "", cancellation.Token);
    await cancellationAccepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
    cancellation.Cancel();
    try { await connect.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Canceled VNC connection unexpectedly succeeded"); }
    catch (OperationCanceledException) { }
}
await cancellationPeer.WaitAsync(TimeSpan.FromSeconds(3));
cancellationListener.Stop();
Check(true, "VNC connection cancellation closes the pending socket and reports cancellation");
var blockedHandshakeListener = new TcpListener(IPAddress.Loopback, 0);
blockedHandshakeListener.Start();
int blockedHandshakePort = ((IPEndPoint)blockedHandshakeListener.LocalEndpoint).Port;
var blockedHandshakeAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var clientVersionReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var blockedHandshakePeerClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var blockedHandshakePeer = Task.Run(async () =>
{
    using var peer = await blockedHandshakeListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
    blockedHandshakeAccepted.TrySetResult();
    using var peerStream = peer.GetStream();
    await peerStream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"));
    byte[] version = await ReadExactlyAsync(peerStream, 12, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
    Check(Encoding.ASCII.GetString(version) == "RFB 003.008\n", "VNC client enters its synchronous RFB handshake before cancellation");
    clientVersionReceived.TrySetResult();
    byte[] next = new byte[1];
    int count = await peerStream.ReadAsync(next.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    blockedHandshakePeerClosed.TrySetResult(count == 0);
});
var retryDisconnectCount = 0;
var retryDisconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using (var retryVnc = new VncSession(new VncClient()))
using (var blockedHandshakeCancellation = new CancellationTokenSource())
{
    retryVnc.Disconnected += () =>
    {
        if (Interlocked.Increment(ref retryDisconnectCount) == 1) retryDisconnected.TrySetResult();
    };
    var blockedConnect = retryVnc.ConnectAsync("127.0.0.1", blockedHandshakePort, "", blockedHandshakeCancellation.Token);
    await blockedHandshakeAccepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await clientVersionReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
    blockedHandshakeCancellation.Cancel();
    try { await blockedConnect.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Canceled VNC handshake unexpectedly succeeded"); }
    catch (OperationCanceledException) { }
    Check(!retryVnc.Client.IsConnected, "Canceling a blocked VNC handshake returns before any receiver thread is started");

    var retryListener = new TcpListener(IPAddress.Loopback, 0);
    retryListener.Start();
    int retryPort = ((IPEndPoint)retryListener.LocalEndpoint).Port;
    var retryPeer = Task.Run(async () =>
    {
        using var peer = await retryListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
        using var peerStream = peer.GetStream();
        await peerStream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        _ = await ReadExactlyAsync(peerStream, 12, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        await peerStream.WriteAsync(new byte[] { 1, 1 });
        _ = await ReadExactlyAsync(peerStream, 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        await peerStream.WriteAsync(new byte[] { 0, 0, 0, 0 });
        _ = await ReadExactlyAsync(peerStream, 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        byte[] serverInit = [0, 2, 0, 2, 8, 8, 0, 1, 0, 7, 0, 7, 0, 3, 0, 3, 6, 0, 0, 0, 0, 0, 0, 4, (byte)'R', (byte)'e', (byte)'t', (byte)'r'];
        await peerStream.WriteAsync(serverInit);
    });
    await retryVnc.ConnectAsync("127.0.0.1", retryPort, "");
    await retryPeer.WaitAsync(TimeSpan.FromSeconds(3));
    await retryDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await Task.Delay(50);
    retryListener.Stop();
    Check(retryDisconnectCount == 1, "Retrying after canceled handshake attaches one disconnect handler and reports remote close once");
    retryVnc.Dispose();
    Check(retryDisconnectCount == 1, "Disposing after retry leaves no subscribed handler to notify late");
}
await blockedHandshakePeer.WaitAsync(TimeSpan.FromSeconds(3));
Check(await blockedHandshakePeerClosed.Task, "Canceling a blocked VNC handshake unblocks the stream and produces peer EOF");
blockedHandshakeListener.Stop();
var handoffListener = new TcpListener(IPAddress.Loopback, 0);
handoffListener.Start();
int handoffPort = ((IPEndPoint)handoffListener.LocalEndpoint).Port;
var handoffAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var handoffPeerClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var handoffPeer = Task.Run(async () =>
{
    using var peer = await handoffListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
    handoffAccepted.TrySetResult();
    var bytes = new byte[32];
    int count = await peer.GetStream().ReadAsync(bytes).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    handoffPeerClosed.TrySetResult(count == 0);
});
var handoffReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseHandoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using (var handoffCancellation = new CancellationTokenSource())
using (var handoffVnc = new VncSession(new VncClient(), async token =>
{
    handoffReached.TrySetResult();
    await releaseHandoff.Task;
}))
{
    var connect = handoffVnc.ConnectAsync("127.0.0.1", handoffPort, "", handoffCancellation.Token);
    await handoffAccepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await handoffReached.Task.WaitAsync(TimeSpan.FromSeconds(3));
    handoffCancellation.Cancel();
    releaseHandoff.TrySetResult();
    try { await connect.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Canceled VNC stream handoff unexpectedly succeeded"); }
    catch (OperationCanceledException) { }
}
await handoffPeer.WaitAsync(TimeSpan.FromSeconds(3));
Check(await handoffPeerClosed.Task, "VNC cancellation before stream handoff closes the socket without starting the protocol handshake");
handoffListener.Stop();
var disposalListener = new TcpListener(IPAddress.Loopback, 0);
disposalListener.Start();
int disposalPort = ((IPEndPoint)disposalListener.LocalEndpoint).Port;
var disposalAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var disposalPeerClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var disposalPeer = Task.Run(async () =>
{
    using var peer = await disposalListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
    disposalAccepted.TrySetResult();
    var bytes = new byte[32];
    int count = await peer.GetStream().ReadAsync(bytes).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    disposalPeerClosed.TrySetResult(count == 0);
});
var disposalHookReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseDisposalHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using (var disposingVnc = new VncSession(new VncClient(), async _ =>
{
    disposalHookReached.TrySetResult();
    await releaseDisposalHook.Task;
}))
{
    var connect = disposingVnc.ConnectAsync("127.0.0.1", disposalPort, "");
    await disposalAccepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await disposalHookReached.Task.WaitAsync(TimeSpan.FromSeconds(3));
    disposingVnc.Dispose();
    releaseDisposalHook.TrySetResult();
    try { await connect.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Disposal during VNC stream handoff unexpectedly succeeded"); }
    catch (OperationCanceledException) { }
}
await disposalPeer.WaitAsync(TimeSpan.FromSeconds(3));
Check(await disposalPeerClosed.Task, "Disposing during the pre-handoff pause cancels connect and closes the peer without a handshake");
disposalListener.Stop();
using (var invalidVnc = new VncSession(new VncClient()))
{
    try { await invalidVnc.ConnectAsync("127.0.0.1", 5900, "123456789"); throw new Exception("A VNC password longer than the protocol limit was accepted"); }
    catch (ArgumentException) { }
}
var disconnectedVncTab = new ConnectionSession("Disconnected VNC", "VNC", "", Guid.NewGuid(), "test") { LiveVncSession = new VncSession(new VncClient()) };
disconnectedVncTab.RefreshVncState();
Check(!disconnectedVncTab.IsLiveVnc && disconnectedVncTab.IsVncDisconnected && disconnectedVncTab.SessionStatus.Contains("double-click to reconnect", StringComparison.Ordinal),
    "A disconnected VNC tab exposes the reconnect state");
disconnectedVncTab.LiveVncSession!.Dispose();
var rdpCloseBeforeEvent = new RdpDisconnectLifecycle();
Check(rdpCloseBeforeEvent.TryBeginClose() && !rdpCloseBeforeEvent.TryBeginClose(), "RDP close requests start only once per control");
Check(!rdpCloseBeforeEvent.CompleteCloseRequest(false) && rdpCloseBeforeEvent.NotifyDisconnected(), "RDP disposal waits for asynchronous disconnect after RequestClose returns");
var partialRdpEventSubscriptions = new List<string>();
var partialSubscriptionFailure = new COMException("Synthetic confirm-close subscription failure");
var partialSubscriptionReports = new List<Exception>();
bool disconnectedEventAttached = false;
bool confirmCloseEventAttached = false;
try
{
    _ = RdpEventSubscriptionSet.Attach(
        () => { disconnectedEventAttached = true; partialRdpEventSubscriptions.Add("add-disconnected"); },
        () => { disconnectedEventAttached = false; partialRdpEventSubscriptions.Add("remove-disconnected"); throw new InvalidOperationException("Synthetic unsubscribe failure"); },
        () => { confirmCloseEventAttached = true; partialRdpEventSubscriptions.Add("add-confirm-close"); throw partialSubscriptionFailure; },
        () => { confirmCloseEventAttached = false; partialRdpEventSubscriptions.Add("remove-confirm-close"); },
        partialSubscriptionReports.Add);
    throw new Exception("A failed RDP event subscription unexpectedly succeeded");
}
catch (COMException error) when (ReferenceEquals(error, partialSubscriptionFailure)) { }
Check(!disconnectedEventAttached && !confirmCloseEventAttached &&
      partialRdpEventSubscriptions.SequenceEqual(["add-disconnected", "add-confirm-close", "remove-confirm-close", "remove-disconnected"]) &&
      partialSubscriptionReports.Count == 1,
    "A throwing RDP event add accessor rolls back its possibly attached handler and prior subscriptions without masking the original failure");
var rdpEventRemovalSequence = new List<string>();
var rdpEventRemovalReports = new List<Exception>();
var completeRdpSubscriptions = RdpEventSubscriptionSet.Attach(
    () => rdpEventRemovalSequence.Add("add-disconnected"),
    () => { rdpEventRemovalSequence.Add("remove-disconnected"); throw new InvalidOperationException("Synthetic disconnect unsubscription failure"); },
    () => rdpEventRemovalSequence.Add("add-confirm-close"),
    () => rdpEventRemovalSequence.Add("remove-confirm-close"),
    rdpEventRemovalReports.Add);
completeRdpSubscriptions.Dispose(rdpEventRemovalReports.Add);
Check(rdpEventRemovalSequence.SequenceEqual(["add-disconnected", "add-confirm-close", "remove-confirm-close", "remove-disconnected"]) && rdpEventRemovalReports.Count == 1,
    "RDP event unsubscription attempts every registered handler when one removal throws");
var rdpCleanupSequence = new List<string>();
RdpCleanupActions.RunBestEffort(
    [() => { rdpCleanupSequence.Add("first"); throw new InvalidOperationException("Synthetic timer stop failure"); },
     () => rdpCleanupSequence.Add("second"),
     () => rdpCleanupSequence.Add("third")],
    _ => throw new InvalidOperationException("Synthetic diagnostic reporter failure"));
Check(rdpCleanupSequence.SequenceEqual(["first", "second", "third"]),
    "RDP disposal cleanup continues through later actions when cleanup and diagnostic reporting both fail");
bool rdpDisposedMarkerSet = false;
bool rdpBaseDisposeCalled = false;
var disposalTestCoordinator = new RdpTeardownCoordinator();
var disposalTestConnectionId = Guid.NewGuid();
var disposalTestLease = disposalTestCoordinator.Register(disposalTestConnectionId);
var disposalTestWait = disposalTestCoordinator.WaitForPendingAsync(disposalTestConnectionId);
RdpDisposalFinalizer.Run(
    [() => throw new InvalidOperationException("Synthetic COM event remove failure"),
     () => throw new ObjectDisposedException("Synthetic RDP timer")],
    () => rdpDisposedMarkerSet = true,
    () => rdpBaseDisposeCalled = true,
    disposalTestLease.Dispose,
    _ => throw new InvalidOperationException("Synthetic disposal diagnostic failure"));
await disposalTestWait.WaitAsync(TimeSpan.FromSeconds(1));
Check(rdpDisposedMarkerSet && rdpBaseDisposeCalled && !disposalTestCoordinator.HasPending(disposalTestConnectionId),
    "RDP disposal reaches the disposed marker, base-dispose callback and teardown-lease completion after injected cleanup and reporting failures");
var rdpTeardowns = new RdpTeardownCoordinator();
var shutdownTeardownA = rdpTeardowns.Register(Guid.NewGuid());
var shutdownTeardownB = rdpTeardowns.Register(Guid.NewGuid());
var waitForAllTeardowns = rdpTeardowns.WaitForAllPendingAsync();
Check(rdpTeardowns.HasAnyPending() && !waitForAllTeardowns.IsCompleted,
    "Application shutdown waits while any RDP ActiveX control is retiring");
shutdownTeardownA.Dispose();
await Task.Yield();
Check(!waitForAllTeardowns.IsCompleted,
    "Application shutdown continues waiting while another RDP ActiveX control is retiring");
shutdownTeardownB.Dispose();
await waitForAllTeardowns;
Check(!rdpTeardowns.HasAnyPending(),
    "Application shutdown proceeds after every RDP ActiveX control is retired");
var orderedDisconnectConnectionId = Guid.NewGuid();
var orderedDisconnectSequence = new List<string>();
RdpTeardownCoordinator.TeardownLease? orderedDisconnectLease = null;
var orderedDisconnectResult = RdpDisconnectEventOrdering.Invoke(
    () => { orderedDisconnectSequence.Add("teardown"); orderedDisconnectLease = rdpTeardowns.Register(orderedDisconnectConnectionId); },
    () => { orderedDisconnectSequence.Add("notify"); Check(rdpTeardowns.HasPending(orderedDisconnectConnectionId), "RDP reconnect gate is registered before the UI is notified of disconnection"); });
Check(orderedDisconnectSequence.SequenceEqual(["teardown", "notify"]) && orderedDisconnectResult.CompletionError is null && orderedDisconnectResult.NotificationError is null,
    "RDP disconnect-event completion runs before the reconnectable UI notification");
orderedDisconnectLease?.Dispose();
var disconnectCompletionFailure = new InvalidOperationException("synthetic completion failure");
bool uiNotifiedAfterCompletionFailure = false;
var failedOrderedDisconnect = RdpDisconnectEventOrdering.Invoke(
    () => throw disconnectCompletionFailure,
    () => uiNotifiedAfterCompletionFailure = true);
Check(ReferenceEquals(failedOrderedDisconnect.CompletionError, disconnectCompletionFailure) && failedOrderedDisconnect.NotificationError is null && !uiNotifiedAfterCompletionFailure,
    "RDP reconnect is not exposed when teardown-handoff registration fails");
var rdpConnectionId = Guid.NewGuid();
var otherRdpConnectionId = Guid.NewGuid();
// Tab close registers the gate synchronously, before its queued native
// Disconnect call can produce OnDisconnected. Reconnect may be requested in
// the same UI turn and must see the gate immediately.
var immediateReconnectConnectionId = Guid.NewGuid();
using (var immediateReconnectLease = rdpTeardowns.Register(immediateReconnectConnectionId))
{
    int immediateControlCreations = 0;
    var immediateReconnect = rdpTeardowns.CreateAfterPendingAsync(
        immediateReconnectConnectionId,
        () => true,
        () => { immediateControlCreations++; return new object(); });
    Check(rdpTeardowns.HasPending(immediateReconnectConnectionId) && !immediateReconnect.IsCompleted && immediateControlCreations == 0,
        "An immediate reconnect sees the close-time RDP gate before the native disconnect event");
}
Check(await rdpTeardowns.CreateAfterPendingAsync(immediateReconnectConnectionId, () => true, () => new object()) is not null,
    "An immediate reconnect proceeds after close-time ActiveX retirement");
var stuckRdpConnectionId = Guid.NewGuid();
using (rdpTeardowns.Register(stuckRdpConnectionId))
{
    int unsafeReplacementCount = 0;
    try
    {
        await rdpTeardowns.CreateAfterPendingAsync(stuckRdpConnectionId, () => true,
            () => { unsafeReplacementCount++; return new object(); }, TimeSpan.FromMilliseconds(20));
        throw new Exception("Reconnect passed a stuck RDP retirement gate");
    }
    catch (TimeoutException) { }
    Check(rdpTeardowns.HasPending(stuckRdpConnectionId) && unsafeReplacementCount == 0,
        "A stuck RDP retirement returns a bounded reconnect error without creating an overlapping control");
}
using (var firstTeardown = rdpTeardowns.Register(rdpConnectionId))
{
    var reconnectWait = rdpTeardowns.WaitForPendingAsync(rdpConnectionId);
    int createdReplacementControls = 0;
    var replacementControl = rdpTeardowns.CreateAfterPendingAsync(rdpConnectionId, () => true, () => { createdReplacementControls++; return new object(); });
    var unrelatedConnect = rdpTeardowns.WaitForPendingAsync(otherRdpConnectionId);
    Check(rdpTeardowns.HasPending(rdpConnectionId) && !reconnectWait.IsCompleted && !replacementControl.IsCompleted && createdReplacementControls == 0, "A replacement ActiveX control waits while the prior RDP teardown lease is held");
    Check(!rdpTeardowns.HasPending(otherRdpConnectionId) && unrelatedConnect.IsCompleted, "An unrelated RDP connection is not blocked by another control's teardown");
    using var secondTeardown = rdpTeardowns.Register(rdpConnectionId);
    firstTeardown.Dispose();
    await Task.Yield();
    Check(!reconnectWait.IsCompleted, "A reconnect waits until every same-connection RDP transport has disconnected");
    secondTeardown.Dispose();
    await reconnectWait;
    Check(await replacementControl is not null && createdReplacementControls == 1, "A replacement ActiveX control starts after the prior teardown lease is retired");
    bool createdAfterCancellation = false;
    Check(await rdpTeardowns.CreateAfterPendingAsync(rdpConnectionId, () => false, () => { createdAfterCancellation = true; return new object(); }) is null && !createdAfterCancellation, "A closed session does not create an unused replacement ActiveX control after waiting");
    Check(!rdpTeardowns.HasPending(rdpConnectionId), "Same-connection RDP reconnect can proceed after its teardown completes");
}
var handoffConnectionId = Guid.NewGuid();
var nativeDisconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var handoffTeardown = rdpTeardowns.Register(handoffConnectionId);
int reconnectsStartedBeforeRetirement = 0;
var reconnectAfterDisconnectCall = rdpTeardowns.CreateAfterPendingAsync(
    handoffConnectionId,
    () => true,
    () => { reconnectsStartedBeforeRetirement++; return new object(); });
using var holdNativeDisconnect = new ManualResetEventSlim();
var nativeDisconnectRequest = RdpDisconnectRequestRunner.RequestAsync(
    () => { nativeDisconnectEntered.TrySetResult(); holdNativeDisconnect.Wait(); });
await nativeDisconnectEntered.Task;
Check(!reconnectAfterDisconnectCall.IsCompleted,
    "A replacement RDP control waits until Windows confirms the old transport ended");
// OnDisconnected makes the visible session tab reconnectable, but it does not
// release the native handoff while Disconnect() is still unwinding.
Check(!reconnectAfterDisconnectCall.IsCompleted && rdpTeardowns.HasPending(handoffConnectionId),
    "A replacement RDP control stays gated after OnDisconnected while the old control is retiring");
Check(!RdpRetirementReadiness.CanRetire(true, true, false),
    "The old ActiveX control remains alive while its native Disconnect call is still in flight");
holdNativeDisconnect.Set();
_ = await nativeDisconnectRequest;
await Task.Yield();
Check(RdpRetirementReadiness.CanRetire(true, false, false) && rdpTeardowns.HasPending(handoffConnectionId),
    "Old ActiveX retirement becomes safe after the native request returns while the same-connection gate remains held");
handoffTeardown.Dispose(); // Represents disposal of the prior ActiveX control.
Check(await reconnectAfterDisconnectCall is not null && reconnectsStartedBeforeRetirement == 1 && !rdpTeardowns.HasPending(handoffConnectionId),
    "A fresh RDP control starts only after the prior ActiveX control is fully retired");
var rdpEventBeforeClose = new RdpDisconnectLifecycle();
Check(rdpEventBeforeClose.TryBeginClose() && !rdpEventBeforeClose.NotifyDisconnected() && rdpEventBeforeClose.CompleteCloseRequest(false), "RDP lifecycle handles OnDisconnected before RequestClose returns");
var rdpRemoteDisconnect = new RdpDisconnectLifecycle();
Check(rdpRemoteDisconnect.NotifyDisconnected() && !rdpRemoteDisconnect.TryBeginClose(), "A server initiated RDP disconnect retires without a redundant client close request");
var disconnectedRdpSession = new ConnectionSession("Disconnected RDP", "RDP", "", Guid.NewGuid(), "test");
disconnectedRdpSession.IsRdpDisconnected = true;
Check(!disconnectedRdpSession.IsLiveRdp && disconnectedRdpSession.SessionStatus.Contains("double-click to reconnect", StringComparison.Ordinal), "A remote-ended RDP tab reports its disconnected state and can be opened again");
var rdpImmediateClose = new RdpDisconnectLifecycle();
Check(rdpImmediateClose.TryBeginClose() && rdpImmediateClose.CompleteCloseRequest(true), "RDP control disposes immediately when RequestClose permits it");
Check(RdpDisconnectLifecycle.IsAlreadyDisconnected(0) && !RdpDisconnectLifecycle.IsAlreadyDisconnected(1) && !RdpDisconnectLifecycle.IsAlreadyDisconnected(2), "RDP teardown waits for OnDisconnected when the control is connected or still establishing a connection");
Check(!RdpRetirementReadiness.CanRetire(true, true, false) && !RdpRetirementReadiness.CanRetire(true, false, true) && RdpRetirementReadiness.CanRetire(true, false, false), "RDP control retirement waits for native disconnect and state polling calls to return");
Check(ConnectionProtocolResolver.Resolve(" rDp ") == ConnectionProtocolKind.Rdp && ConnectionProtocolResolver.Resolve("sSh2") == ConnectionProtocolKind.Ssh && ConnectionProtocolResolver.Resolve("VNC") == ConnectionProtocolKind.Vnc && ConnectionProtocolResolver.Resolve("telnet") == ConnectionProtocolKind.Telnet && ConnectionProtocolResolver.Resolve("https") == ConnectionProtocolKind.Web && ConnectionProtocolResolver.Resolve("UNKNOWN") == ConnectionProtocolKind.Unsupported, "Saved protocol dispatch is case-insensitive and consistent across connect and reconnect workflows");
Check(QuickConnectGatewayValidation.HasGatewayDetailsWithoutHost(true, "", "", "CORP", "") &&
      QuickConnectGatewayValidation.HasGatewayDetailsWithoutHost(true, "", "gateway-user", "", "") &&
      QuickConnectGatewayValidation.HasGatewayDetailsWithoutHost(true, "", "", "", "gateway-password"),
    "Quick Connect rejects domain-only, username-only, and password-only gateway details when no gateway host is supplied");
Check(!QuickConnectGatewayValidation.HasGatewayDetailsWithoutHost(true, "gateway.example.test", "", "CORP", "") &&
      !QuickConnectGatewayValidation.HasGatewayDetailsWithoutHost(false, "", "", "CORP", ""),
    "Quick Connect accepts gateway details with a host and ignores optional gateway fields for non-RDP protocols");
Check(WorkspaceShortcutResolver.Resolve(Key.N, ModifierKeys.Control, false) == WorkspaceShortcut.NewConnection &&
      WorkspaceShortcutResolver.Resolve(Key.N, ModifierKeys.Control | ModifierKeys.Shift, false) == WorkspaceShortcut.NewFolder &&
      WorkspaceShortcutResolver.Resolve(Key.W, ModifierKeys.Control, false) == WorkspaceShortcut.CloseSession &&
      WorkspaceShortcutResolver.Resolve(Key.Enter, ModifierKeys.Alt, false) == WorkspaceShortcut.ConnectionProperties &&
      WorkspaceShortcutResolver.Resolve(Key.D, ModifierKeys.Control, false) == WorkspaceShortcut.Duplicate &&
      WorkspaceShortcutResolver.Resolve(Key.F5, ModifierKeys.None, false) == WorkspaceShortcut.Refresh,
    "Workspace shortcut resolver maps global actions consistently");
Check(WorkspaceShortcutResolver.Resolve(Key.N, ModifierKeys.Control, true) is null &&
      WorkspaceShortcutResolver.Resolve(Key.N, ModifierKeys.Control | ModifierKeys.Shift, true) is null &&
      WorkspaceShortcutResolver.Resolve(Key.W, ModifierKeys.Control, true) is null &&
      WorkspaceShortcutResolver.Resolve(Key.Enter, ModifierKeys.Alt, true) is null &&
      WorkspaceShortcutResolver.Resolve(Key.D, ModifierKeys.Control, true) is null &&
      WorkspaceShortcutResolver.Resolve(Key.F5, ModifierKeys.None, true) is null,
    "Text-entry focus suppresses workspace shortcuts");
Check(TreeDropPlacementResolver.Resolve(true, 0.29) == TreeDropPlacement.Before && TreeDropPlacementResolver.Resolve(true, 0.3) == TreeDropPlacement.Into && TreeDropPlacementResolver.Resolve(true, 0.7) == TreeDropPlacement.Into && TreeDropPlacementResolver.Resolve(true, 0.71) == TreeDropPlacement.After, "Folder drag targets use stable before, into and after drop regions");
Check(TreeDropPlacementResolver.Resolve(false, 0.499) == TreeDropPlacement.Before && TreeDropPlacementResolver.Resolve(false, 0.5) == TreeDropPlacement.After && TreeDropPlacementResolver.GetVerticalFraction(30, 20) == 1 && TreeDropPlacementResolver.GetVerticalFraction(10, 0) == 0.5, "Connection drag targets and missing header geometry use deterministic placement");
using (var disconnectGate = new ManualResetEventSlim())
{
    int requestMethodReturned = 0;
    int disconnectRanBeforeRequestReturned = 0;
    var disconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var asyncDisconnect = RdpDisconnectRequestRunner.RequestAsync(() =>
    {
        if (Volatile.Read(ref requestMethodReturned) == 0)
            Interlocked.Exchange(ref disconnectRanBeforeRequestReturned, 1);
        disconnectEntered.TrySetResult();
        disconnectGate.Wait();
    });
    Volatile.Write(ref requestMethodReturned, 1);
    try
    {
        await disconnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!asyncDisconnect.IsCompleted && Volatile.Read(ref disconnectRanBeforeRequestReturned) == 0, "A slow synchronous ActiveX disconnect runs asynchronously without blocking its caller");
    }
    finally { disconnectGate.Set(); }
    Check(!(await asyncDisconnect).AlreadyDisconnected, "An active RDP control completes the asynchronous disconnect request without blocking its caller");
}
var simulatedNativeDisconnectError = new InvalidOperationException("simulated native disconnect failure");
var failedNativeDisconnectRequest = await RdpDisconnectRequestRunner.RequestAsync(() => throw simulatedNativeDisconnectError);
Check(!failedNativeDisconnectRequest.AlreadyDisconnected && ReferenceEquals(failedNativeDisconnectRequest.Failure, simulatedNativeDisconnectError), "A native RDP disconnect error is returned for lifecycle polling without escaping the asynchronous request");
var sshRemoteClose = new SshSessionLifecycle();
Check(sshRemoteClose.IsConnected && sshRemoteClose.TryMarkRemoteClosed() && !sshRemoteClose.IsConnected && !sshRemoteClose.TryMarkRemoteClosed(), "SSH remote closure transitions the session once to disconnected");
Check(sshRemoteClose.TryBeginDispose() && sshRemoteClose.IsDisposed && !sshRemoteClose.TryBeginDispose() && !sshRemoteClose.TryMarkRemoteClosed(), "SSH session cleanup is idempotent and suppresses a late remote-close notification");
var terminalOutput = new TerminalOutputBuffer(12);
terminalOutput.Append("first\n"); terminalOutput.Append("second\n"); terminalOutput.Append("latest");
Check(terminalOutput.Text.Length <= 12 && terminalOutput.Text.EndsWith("latest", StringComparison.Ordinal), "SSH terminal history stays bounded while retaining the latest output");
var sshDisplay = new SshTerminalOutputBuffer(128);
sshDisplay.Append("old output\r\nclear\r\n\u001b[H\u001b[2");
string clearedSshDisplay = sshDisplay.Append("J\u001b[3J\u001b[32mready$ \u001b[0m");
Check(clearedSshDisplay == "ready$ ", "SSH ANSI clear-screen sequences clear prior history and color sequences remain invisible");
var splitSshEscape = new SshTerminalOutputBuffer(128);
splitSshEscape.Append("before\u001b]");
string splitOscOutput = splitSshEscape.Append("0;terminal title\u0007after");
Check(splitOscOutput == "beforeafter", "SSH OSC title sequences split across output chunks are stripped without losing terminal text");
var unicodeTerminalOutput = new TerminalOutputBuffer(2); unicodeTerminalOutput.Append("a\U0001F600");
Check(unicodeTerminalOutput.Text == "\U0001F600", "SSH terminal history trims Unicode without splitting surrogate pairs");
string pumpedTerminalOutput = "";
var terminalPump = new TerminalOutputPump(text => pumpedTerminalOutput += text, Dispatcher.CurrentDispatcher, maxPendingCharacters: 32);
Task.Run(() => { for (int i = 0; i < 100; i++) terminalPump.Append("chunk-"); terminalPump.Append("tail"); })
    .GetAwaiter().GetResult();
var terminalPumpFrame = new DispatcherFrame();
var terminalPumpDeadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
terminalPumpDeadline.Tick += (_, _) => { terminalPumpDeadline.Stop(); terminalPumpFrame.Continue = false; };
terminalPumpDeadline.Start();
var terminalPumpPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
terminalPumpPoll.Tick += (_, _) => { if (pumpedTerminalOutput.EndsWith("tail", StringComparison.Ordinal)) terminalPumpFrame.Continue = false; };
terminalPumpPoll.Start();
Dispatcher.PushFrame(terminalPumpFrame);
terminalPumpDeadline.Stop(); terminalPumpPoll.Stop();
Check(pumpedTerminalOutput.Length <= 32 && pumpedTerminalOutput.EndsWith("tail", StringComparison.Ordinal), "Terminal output pump coalesces background chunks into a bounded UI update");
terminalPump.Dispose(); terminalPump.Append("after close");
int closedTerminalPumpCallbacks = 0;
var closedTerminalPump = new TerminalOutputPump(_ => Interlocked.Increment(ref closedTerminalPumpCallbacks), Dispatcher.CurrentDispatcher, maxPendingCharacters: 32);
closedTerminalPump.Append("queued before session close");
closedTerminalPump.Dispose();
var closedTerminalPumpFrame = new DispatcherFrame();
var closedTerminalPumpTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(100) };
closedTerminalPumpTimer.Tick += (_, _) => { closedTerminalPumpTimer.Stop(); closedTerminalPumpFrame.Continue = false; };
closedTerminalPumpTimer.Start();
Dispatcher.PushFrame(closedTerminalPumpFrame);
Check(closedTerminalPumpCallbacks == 0, "Closing a terminal session drops its already queued dispatcher drain");
var cadenceTerminalPumpDrains = new List<long>();
var cadenceTerminalPump = new TerminalOutputPump(_ => cadenceTerminalPumpDrains.Add(System.Diagnostics.Stopwatch.GetTimestamp()), Dispatcher.CurrentDispatcher, maxPendingCharacters: 4096);
var cadenceProducer = Task.Run(async () =>
{
    for (int i = 0; i < 120; i++)
    {
        cadenceTerminalPump.Append($"chunk-{i:D3}\n");
        await Task.Delay(2);
    }
    cadenceTerminalPump.Append("cadence-tail");
});
long cadenceCompleteObserved = 0;
var cadencePumpFrame = new DispatcherFrame();
var cadencePumpTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(10) };
cadencePumpTimer.Tick += (_, _) =>
{
    if (!cadenceProducer.IsCompleted) return;
    if (cadenceCompleteObserved == 0) cadenceCompleteObserved = System.Diagnostics.Stopwatch.GetTimestamp();
    if (System.Diagnostics.Stopwatch.GetElapsedTime(cadenceCompleteObserved) < TimeSpan.FromMilliseconds(120)) return;
    cadencePumpTimer.Stop(); cadencePumpFrame.Continue = false;
};
cadencePumpTimer.Start();
Dispatcher.PushFrame(cadencePumpFrame);
cadenceProducer.GetAwaiter().GetResult();
bool cadenceRespected = cadenceTerminalPumpDrains.Count > 1 && cadenceTerminalPumpDrains.Zip(cadenceTerminalPumpDrains.Skip(1))
    .All(pair => System.Diagnostics.Stopwatch.GetElapsedTime(pair.First, pair.Second) >= TimeSpan.FromMilliseconds(40));
Check(cadenceRespected, $"Terminal stream UI drains respect the 50 ms minimum cadence (observed {cadenceTerminalPumpDrains.Count} drains)");
cadenceTerminalPump.Dispose();
var testDir = Path.Combine(Path.GetTempPath(), "WayPointTests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testDir);
var replacementWorkspaceVm = new WorkspaceViewModel(Path.Combine(testDir, "mutation-outcome-replacement.json"));
replacementWorkspaceVm.ShowSqlWorkspace(Array.Empty<ConnectionNode>(), contextProfileB.Database, writable: true,
    workspaceIdentity: SqlWorkspaceKey.For(contextProfileB));
string replacementWorkspaceIdentity = replacementWorkspaceVm.WorkspaceIdentity;
var staleCommittedMoveRoute = SqlMutationOutcomeRouter.Route(SqlMutationOutcomeKind.CommittedRefreshFailure,
    operationGeneration: 8, currentGeneration: 9, currentWorkspaceIsSql: replacementWorkspaceVm.IsSqlWorkspace,
    affectedProfile: contextProfileA);
if (staleCommittedMoveRoute.SuspendCurrentWorkspaceWrites) replacementWorkspaceVm.SuspendSqlWrites();
Check(staleCommittedMoveRoute.Kind == SqlMutationOutcomeKind.CommittedRefreshFailure &&
    staleCommittedMoveRoute.NotifyUser && staleCommittedMoveRoute.InspectBeforeRetry &&
    staleCommittedMoveRoute.AffectedTarget == $"{contextProfileA.Server} / {contextProfileA.Database}" &&
    !staleCommittedMoveRoute.TargetIsCurrentWorkspace && !staleCommittedMoveRoute.SuspendCurrentWorkspaceWrites &&
    replacementWorkspaceVm.IsSqlWorkspaceWritable && replacementWorkspaceVm.WorkspaceIdentity == replacementWorkspaceIdentity,
    "A committed move from a stale workspace identifies its captured target and leaves the replacement SQL workspace connected and writable");
var staleUnknownCommitRoute = SqlMutationOutcomeRouter.Route(SqlMutationOutcomeKind.UnknownCommit,
    operationGeneration: 8, currentGeneration: 9, currentWorkspaceIsSql: replacementWorkspaceVm.IsSqlWorkspace,
    affectedProfile: contextProfileA);
if (staleUnknownCommitRoute.SuspendCurrentWorkspaceWrites) replacementWorkspaceVm.SuspendSqlWrites();
Check(staleUnknownCommitRoute.Kind == SqlMutationOutcomeKind.UnknownCommit &&
    staleUnknownCommitRoute.NotifyUser && staleUnknownCommitRoute.InspectBeforeRetry &&
    staleUnknownCommitRoute.AffectedTarget == $"{contextProfileA.Server} / {contextProfileA.Database}" &&
    !staleUnknownCommitRoute.TargetIsCurrentWorkspace && !staleUnknownCommitRoute.SuspendCurrentWorkspaceWrites &&
    replacementWorkspaceVm.IsSqlWorkspaceWritable && replacementWorkspaceVm.WorkspaceIdentity == replacementWorkspaceIdentity,
    "An unknown commit from a stale workspace names that target for inspection without suspending the replacement workspace");

// Committed refresh and restore outcomes have distinct current/stale workspace handling.
var currentRefreshFailureVm = new WorkspaceViewModel(Path.Combine(testDir, "mutation-refresh-failure.json"));
currentRefreshFailureVm.ShowSqlWorkspace(Array.Empty<ConnectionNode>(), contextProfileA.Database, writable: true,
    workspaceIdentity: SqlWorkspaceKey.For(contextProfileA));
var currentRefreshFailureRoute = SqlMutationOutcomeRouter.Route(SqlMutationOutcomeKind.CommittedRefreshFailure,
    operationGeneration: 10, currentGeneration: 10, currentWorkspaceIsSql: currentRefreshFailureVm.IsSqlWorkspace,
    affectedProfile: contextProfileA);
if (currentRefreshFailureRoute.SuspendCurrentWorkspaceWrites) currentRefreshFailureVm.SuspendSqlWrites();
Check(currentRefreshFailureRoute.NotifyUser && currentRefreshFailureRoute.InspectBeforeRetry &&
    currentRefreshFailureRoute.TargetIsCurrentWorkspace && currentRefreshFailureRoute.SuspendCurrentWorkspaceWrites &&
    currentRefreshFailureRoute.AffectedTarget == $"{contextProfileA.Server} / {contextProfileA.Database}" &&
    currentRefreshFailureVm.IsSqlWorkspace && !currentRefreshFailureVm.IsSqlWorkspaceWritable,
    "A committed SQL mutation whose current-workspace refresh failed requires inspection and suspends further writes");

var staleRestoreRoute = SqlMutationOutcomeRouter.Route(SqlMutationOutcomeKind.CommittedRefreshFailure,
    operationGeneration: 8, currentGeneration: 9, currentWorkspaceIsSql: replacementWorkspaceVm.IsSqlWorkspace,
    affectedProfile: contextProfileA);
if (staleRestoreRoute.SuspendCurrentWorkspaceWrites) replacementWorkspaceVm.SuspendSqlWrites();
Check(staleRestoreRoute.NotifyUser && staleRestoreRoute.InspectBeforeRetry &&
    !staleRestoreRoute.TargetIsCurrentWorkspace && !staleRestoreRoute.SuspendCurrentWorkspaceWrites &&
    staleRestoreRoute.AffectedTarget == $"{contextProfileA.Server} / {contextProfileA.Database}" &&
    replacementWorkspaceVm.IsSqlWorkspaceWritable && replacementWorkspaceVm.WorkspaceIdentity == replacementWorkspaceIdentity,
    "A committed restore from a stale workspace identifies its original SQL target without affecting the replacement workspace");

var atomicTarget = Path.Combine(testDir, "atomic-replacement.txt");
var atomicTemporary = atomicTarget + ".tmp";
File.WriteAllText(atomicTarget, "previous"); File.WriteAllText(atomicTemporary, "replacement");
AtomicFile.Replace(atomicTemporary, atomicTarget);
Check(File.ReadAllText(atomicTarget) == "replacement" && !File.Exists(atomicTemporary), "Atomic replacement installs the staged file and removes its temporary name");
var settingsPath = Path.Combine(testDir, "settings.json");
var defaults = new WayPointAppSettings("Dark");
var settingsStore = new ApplicationSettingsStore(settingsPath);
Check(settingsStore.Load(defaults) is { CanSave: true, Settings.Theme: "Dark" }, "Missing settings use application defaults without failing the store");
var sqlPreferenceId = Guid.NewGuid();
const string sqlPreferenceKey = "TEST-SERVER|WAYPOINT-TEST|WINDOWS";
var expectedSettings = defaults with
{
    Theme = "Light", Accent = "Violet", DefaultConnectionProtocol = "ssh", ShowStatusBar = false, Width = 1450, StartMaximized = true,
    SqlFavorites = new Dictionary<string, Guid[]> { [sqlPreferenceKey] = [sqlPreferenceId] },
    SqlRecent = new Dictionary<string, Guid[]> { [sqlPreferenceKey] = [sqlPreferenceId] }
};
settingsStore.Save(expectedSettings);
Check(IsProtectedFile(settingsPath), "Saved application settings are DPAPI protected");
var settingsReload = new ApplicationSettingsStore(settingsPath).Load(defaults);
Check(settingsReload.CanSave && settingsReload.Settings is { Theme: "Light", Accent: "Violet", DefaultConnectionProtocol: "SSH", ShowStatusBar: false, Width: 1450, StartMaximized: true }, "Protected application settings round-trip with normalized values");
Check(settingsReload.Settings.SqlFavorites?.GetValueOrDefault(sqlPreferenceKey)?.SequenceEqual([sqlPreferenceId]) == true && settingsReload.Settings.SqlRecent?.GetValueOrDefault(sqlPreferenceKey)?.SequenceEqual([sqlPreferenceId]) == true, "SQL favorites and recent history round-trip in the protected user settings store");
settingsStore.Save(expectedSettings with { Width = 1600 });
var settingsBackup = new ApplicationSettingsStore(settingsPath + ".bak").Load(defaults);
Check(settingsBackup.CanSave && settingsBackup.Settings.Width == 1450 && new ApplicationSettingsStore(settingsPath).Load(defaults).Settings.Width == 1600, "Settings saves keep a protected rollback copy of the previous version");
var legacySettingsPath = Path.Combine(testDir, "legacy-settings.json");
File.WriteAllText(legacySettingsPath, "{\"Theme\":\"Light\",\"Width\":1370,\"DefaultConnectionProtocol\":\"ssh\"}");
var migratedSettings = new ApplicationSettingsStore(legacySettingsPath).Load(defaults);
Check(migratedSettings.CanSave && migratedSettings.Settings is { Theme: "Light", Width: 1370, DefaultConnectionProtocol: "SSH", ShowToolbar: true, ShowStatusBar: true, ShowConnectionsPanel: true, StartMaximized: false } && IsProtectedFile(legacySettingsPath) && IsProtectedFile(legacySettingsPath + ".bak"), "Legacy settings preserve defaults for missing fields and migrate with a protected recovery backup");
var corruptSettingsPath = Path.Combine(testDir, "corrupt-settings.json");
File.WriteAllText(corruptSettingsPath, "{ invalid settings");
var corruptSettingsStore = new ApplicationSettingsStore(corruptSettingsPath);
Check(corruptSettingsStore.Load(defaults) is { CanSave: false, Issue: SettingsStoreIssue.InvalidJson }, "Invalid settings fail closed without allowing overwrite");
corruptSettingsStore.Save(expectedSettings);
Check(File.ReadAllText(corruptSettingsPath) == "{ invalid settings", "Saving after a corrupt settings load preserves the original file");
var vm = new WorkspaceViewModel(Path.Combine(testDir, "connections.json"));
EnsureSampleConnectionsForTest(vm);
string oversizedRootStorePath = Path.Combine(testDir, "oversized-roots.json");
var oversizedRoots = Enumerable.Range(0, 10001)
    .Select(index => new ConnectionNode { Name = $"Root {index}", Protocol = "RDP", Host = $"host-{index}.example.test" })
    .ToList();
try
{
    new LocalConnectionRepository(oversizedRootStorePath).Save(oversizedRoots, []);
    throw new Exception("An oversized root connection list was saved");
}
catch (InvalidDataException) { }
Check(!File.Exists(oversizedRootStorePath) && !File.Exists(oversizedRootStorePath + ".tmp"),
    "The local repository rejects a root count its loader would refuse without leaving a partial store");
var concurrentStorePath = Path.Combine(testDir, "concurrent-local-store.json");
var localWriterA = new LocalConnectionRepository(concurrentStorePath);
localWriterA.Save([new ConnectionNode { Name = "Concurrent baseline", Protocol = "RDP", Host = "baseline.example.test" }], []);
var localTreeA = localWriterA.Load();
var localRecycleA = localWriterA.LoadRecycleBin();
var localWriterB = new LocalConnectionRepository(concurrentStorePath);
var localTreeB = localWriterB.Load();
var localRecycleB = localWriterB.LoadRecycleBin();
localTreeA[0].Name = "Saved by first process";
localWriterA.Save(localTreeA, localRecycleA);
localTreeB[0].Name = "Stale overwrite attempt";
try
{
    localWriterB.Save(localTreeB, localRecycleB);
    throw new Exception("A stale local workspace overwrote the first process save");
}
catch (IOException ex) when (ex.Message.Contains("changed in another WayPoint process", StringComparison.Ordinal)) { }
var verifiedLocalStore = new LocalConnectionRepository(concurrentStorePath).Load();
Check(verifiedLocalStore[0].Name == "Saved by first process" && !File.Exists(concurrentStorePath + ".txn"),
    "Local workspace writes reject a stale second-process snapshot without replacing the winning file");
var sidecarSeedWriter = new LocalConnectionRepository(concurrentStorePath);
Guid recentBaselineId = Guid.NewGuid();
sidecarSeedWriter.SaveRecentIds([recentBaselineId]);
var activityBaseline = new ActivityEntry(DateTimeOffset.UtcNow.AddMinutes(-1), "BASELINE", "Original activity");
sidecarSeedWriter.SaveActivity([activityBaseline]);
var recentWriterA = new LocalConnectionRepository(concurrentStorePath);
var recentWriterB = new LocalConnectionRepository(concurrentStorePath);
var activityWriterA = new LocalConnectionRepository(concurrentStorePath);
var activityWriterB = new LocalConnectionRepository(concurrentStorePath);
recentWriterA.LoadRecentIds(); recentWriterB.LoadRecentIds();
activityWriterA.LoadActivity(); activityWriterB.LoadActivity();
Guid recentAdditionA = Guid.NewGuid();
Guid recentAdditionB = Guid.NewGuid();
var activityAdditionA = new ActivityEntry(DateTimeOffset.UtcNow, "A", "First writer");
var activityAdditionB = new ActivityEntry(DateTimeOffset.UtcNow.AddSeconds(1), "B", "Second writer");
recentWriterA.SaveRecentIds([recentAdditionA, recentBaselineId]);
recentWriterB.SaveRecentIds([recentAdditionB, recentBaselineId]);
activityWriterA.SaveActivity([activityAdditionA, activityBaseline]);
activityWriterB.SaveActivity([activityAdditionB, activityBaseline]);
var mergedSidecarRepository = new LocalConnectionRepository(concurrentStorePath);
Check(mergedSidecarRepository.LoadRecentIds().SequenceEqual([recentAdditionB, recentAdditionA, recentBaselineId]) &&
      mergedSidecarRepository.LoadActivity().Select(entry => entry.Item).SequenceEqual(["Second writer", "First writer", "Original activity"]),
    "Stale recent and activity snapshots merge independent additions instead of dropping the earlier writer");
var recentRemovalWriter = new LocalConnectionRepository(concurrentStorePath);
var recentConcurrentWriter = new LocalConnectionRepository(concurrentStorePath);
var recentRemovalBaseline = recentRemovalWriter.LoadRecentIds();
recentConcurrentWriter.LoadRecentIds();
Guid concurrentRecentAddition = Guid.NewGuid();
recentConcurrentWriter.SaveRecentIds([concurrentRecentAddition, ..recentRemovalBaseline]);
recentRemovalWriter.SaveRecentIds([recentAdditionB, recentBaselineId]);
Check(new LocalConnectionRepository(concurrentStorePath).LoadRecentIds().SequenceEqual([concurrentRecentAddition, recentAdditionB, recentBaselineId]),
    "An intentional stale recent removal is applied while a newer unrelated recent addition is preserved");
var activityRemovalWriter = new LocalConnectionRepository(concurrentStorePath);
var activityConcurrentWriter = new LocalConnectionRepository(concurrentStorePath);
var activityRemovalBaseline = activityRemovalWriter.LoadActivity();
activityConcurrentWriter.LoadActivity();
var concurrentActivityAddition = new ActivityEntry(DateTimeOffset.UtcNow.AddSeconds(2), "C", "Concurrent activity");
activityConcurrentWriter.SaveActivity([concurrentActivityAddition, ..activityRemovalBaseline]);
activityRemovalWriter.SaveActivity([activityAdditionB, activityBaseline]);
Check(new LocalConnectionRepository(concurrentStorePath).LoadActivity().Select(entry => entry.Item)
        .SequenceEqual(["Concurrent activity", "Second writer", "Original activity"]),
    "An intentional stale activity removal is applied while a newer unrelated activity addition is preserved");
var recentClearWriter = new LocalConnectionRepository(concurrentStorePath);
var recentClearConcurrentWriter = new LocalConnectionRepository(concurrentStorePath);
var recentClearBaseline = recentClearWriter.LoadRecentIds();
recentClearConcurrentWriter.LoadRecentIds();
recentClearConcurrentWriter.SaveRecentIds([Guid.NewGuid(), ..recentClearBaseline]);
recentClearWriter.SaveRecentIds([]);
var activityClearWriter = new LocalConnectionRepository(concurrentStorePath);
var activityClearConcurrentWriter = new LocalConnectionRepository(concurrentStorePath);
var activityClearBaseline = activityClearWriter.LoadActivity();
activityClearConcurrentWriter.LoadActivity();
activityClearConcurrentWriter.SaveActivity([new ActivityEntry(DateTimeOffset.UtcNow.AddSeconds(3), "D", "Concurrent activity"), ..activityClearBaseline]);
activityClearWriter.SaveActivity([]);
Check(new LocalConnectionRepository(concurrentStorePath).LoadRecentIds().Count == 0 &&
      new LocalConnectionRepository(concurrentStorePath).LoadActivity().Count == 0,
    "An explicit empty recent or activity save intentionally clears the list, including concurrent entries");
var repeatedWriterA = new LocalConnectionRepository(concurrentStorePath);
var repeatedWriterB = new LocalConnectionRepository(concurrentStorePath);
Guid repeatedBaselineId = Guid.NewGuid();
var repeatedActivityBaseline = new ActivityEntry(DateTimeOffset.UtcNow.AddMinutes(-1), "BASELINE", "Repeated baseline");
repeatedWriterA.SaveRecentIds([repeatedBaselineId]);
repeatedWriterA.SaveActivity([repeatedActivityBaseline]);
repeatedWriterA.LoadRecentIds(); repeatedWriterB.LoadRecentIds();
repeatedWriterA.LoadActivity(); repeatedWriterB.LoadActivity();
Guid repeatedAdditionA = Guid.NewGuid();
Guid repeatedAdditionB = Guid.NewGuid();
Guid repeatedAdditionC = Guid.NewGuid();
var repeatedActivityA = new ActivityEntry(DateTimeOffset.UtcNow, "A", "Repeated A");
var repeatedActivityB = new ActivityEntry(DateTimeOffset.UtcNow.AddSeconds(1), "B", "Repeated B");
var repeatedActivityC = new ActivityEntry(DateTimeOffset.UtcNow.AddSeconds(2), "C", "Repeated C");
repeatedWriterA.SaveRecentIds([repeatedAdditionA, repeatedBaselineId]);
repeatedWriterB.SaveRecentIds([repeatedAdditionB, repeatedBaselineId]);
repeatedWriterB.SaveRecentIds([repeatedAdditionC, repeatedAdditionB, repeatedBaselineId]);
repeatedWriterA.SaveActivity([repeatedActivityA, repeatedActivityBaseline]);
repeatedWriterB.SaveActivity([repeatedActivityB, repeatedActivityBaseline]);
repeatedWriterB.SaveActivity([repeatedActivityC, repeatedActivityB, repeatedActivityA, repeatedActivityBaseline]);
var repeatedMergedSidecars = new LocalConnectionRepository(concurrentStorePath);
Check(repeatedMergedSidecars.LoadRecentIds().SequenceEqual([repeatedAdditionC, repeatedAdditionB, repeatedAdditionA, repeatedBaselineId]) &&
      repeatedMergedSidecars.LoadActivity().Select(entry => entry.Item).SequenceEqual(["Repeated C", "Repeated B", "Repeated A", "Repeated baseline"]),
    "A process with a stale in-memory list can save repeated additions without dropping or duplicating earlier merged entries");
var lockAliasRoot = Path.Combine(testDir, "workspace-lock-alias-root");
var lockAlias = Path.Combine(testDir, "workspace-lock-alias");
Directory.CreateDirectory(lockAliasRoot);
bool lockAliasCreated = false;
try
{
    Directory.CreateSymbolicLink(lockAlias, lockAliasRoot);
    lockAliasCreated = true;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
if (lockAliasCreated)
{
    using var canonicalWorkspaceLock = LocalConnectionRepository.AcquireWorkspaceLock(Path.Combine(lockAliasRoot, "connections.json"));
    using var reentrantAliasLock = LocalConnectionRepository.AcquireWorkspaceLock(Path.Combine(lockAlias, "connections.json"));
    using var aliasAttemptStarted = new ManualResetEventSlim();
    var aliasedLockAttempt = Task.Run(() =>
    {
        aliasAttemptStarted.Set();
        using var aliasedWorkspaceLock = LocalConnectionRepository.AcquireWorkspaceLock(Path.Combine(lockAlias, "connections.json"));
    });
    Check(aliasAttemptStarted.Wait(TimeSpan.FromSeconds(2)), "The alternate workspace path lock attempt started");
    Thread.Sleep(150);
    Check(!aliasedLockAttempt.IsCompleted, "A directory symlink alias cannot bypass the shared workspace lock and re-enters safely on the owning thread");
    reentrantAliasLock.Dispose();
    Thread.Sleep(100);
    Check(!aliasedLockAttempt.IsCompleted, "Releasing a nested alias lease keeps the outer workspace lock held");
    canonicalWorkspaceLock.Dispose();
    Check(aliasedLockAttempt.Wait(TimeSpan.FromSeconds(2)), "The aliased workspace lock proceeds after the canonical lock is released");
    Directory.Delete(lockAlias);
}
var refreshPath = Path.Combine(testDir, "refresh-connections.json");
var refreshReader = new WorkspaceViewModel(refreshPath);
var refreshWriter = new WorkspaceViewModel(refreshPath);
if (!FlattenNodes(refreshReader.AllRoots).Any())
{
    var refreshFixtureFolder = refreshWriter.AddLocalToFolder("Refresh fixture", "Folder", "", null);
    refreshWriter.AddLocalToFolder("Refresh fixture connection", "HTTPS", "refresh.example.test", refreshFixtureFolder.Id);
    refreshReader.RefreshCommand.Execute(null);
}
var selectedBeforeRefresh = FlattenNodes(refreshReader.AllRoots).First(node => !node.IsFolder);
var expandedBeforeRefresh = FlattenNodes(refreshReader.AllRoots).First(node => node.IsFolder);
refreshReader.Selected = selectedBeforeRefresh;
expandedBeforeRefresh.IsExpanded = true;
refreshReader.Search = "no matching connection";
var addedOutsideReader = refreshWriter.AddLocal("Added in another instance", "HTTPS", "portal.example.test");
refreshReader.RefreshCommand.Execute(null);
Check(refreshReader.FindById(addedOutsideReader.Id) is not null && refreshReader.Search == "", "Refresh reloads validated persisted changes made by another workspace instance and clears the active search");
Check(refreshReader.Selected?.Id == selectedBeforeRefresh.Id && FlattenNodes(refreshReader.AllRoots).First(node => node.Id == expandedBeforeRefresh.Id).IsExpanded, "Refresh retains the selected connection and expanded folder state when their IDs remain present");
var openVm = new WorkspaceViewModel(Path.Combine(testDir, "open-session-connections.json"));
openVm.AddLocal("Open session fixture", "RDP", "rdp.example.test");
var connectionToOpen = FlattenNodes(openVm.AllRoots).First(node => !node.IsFolder);
var alreadyPreparingSession = openVm.AddRdpSession(connectionToOpen);
int duplicateOpenRequests = 0;
openVm.ConnectionRequested += _ => duplicateOpenRequests++;
openVm.Selected = connectionToOpen;
openVm.OpenCommand.Execute(null);
Check(ReferenceEquals(openVm.SelectedTab, alreadyPreparingSession) && duplicateOpenRequests == 0, "Opening a connection that is already connecting selects its existing session instead of starting a duplicate transport");
Check(alreadyPreparingSession.RdpPreparationMessage.StartsWith("Starting a fresh Remote Desktop control", StringComparison.Ordinal), "A new RDP tab explains that its first control is starting");
var waitingVm = new WorkspaceViewModel(Path.Combine(testDir, "waiting-session-connections.json"));
waitingVm.AddLocal("Waiting session fixture", "RDP", "rdp.example.test");
var waitingConnection = FlattenNodes(waitingVm.AllRoots).First(node => !node.IsFolder);
var waitingSession = waitingVm.AddRdpSession(waitingConnection, waitingForPreviousTransport: true);
Check(waitingSession.RdpPreparationMessage.StartsWith("Waiting for the previous session to disconnect", StringComparison.Ordinal), "A quick RDP reconnect explains that the previous transport is still closing");
string sessionMetadataFailurePath = Path.Combine(testDir, "session-metadata-failure", "connections.json");
var sessionMetadataFailureVm = new WorkspaceViewModel(sessionMetadataFailurePath);
var sessionMetadataFailureConnection = new ConnectionNode { Name = "Session metadata fixture", Protocol = "RDP", Host = "rdp.example.test" };
Directory.CreateDirectory(sessionMetadataFailurePath + ".recent.json");
Directory.CreateDirectory(sessionMetadataFailurePath + ".activity.json");
string? priorWaypointHome = Environment.GetEnvironmentVariable("WAYPOINT_HOME");
Environment.SetEnvironmentVariable("WAYPOINT_HOME", testDir);
try
{
    var connectedDespiteMetadataFailure = sessionMetadataFailureVm.AddRdpSession(sessionMetadataFailureConnection);
    Check(sessionMetadataFailureVm.Sessions.Contains(connectedDespiteMetadataFailure) &&
          ReferenceEquals(sessionMetadataFailureVm.FindActiveSessionForConnection(sessionMetadataFailureConnection.Id), connectedDespiteMetadataFailure),
        "Recent-use and activity persistence failures do not discard an attached remote session");
}
finally { Environment.SetEnvironmentVariable("WAYPOINT_HOME", priorWaypointHome); }
var originWorkspaceVm = new WorkspaceViewModel(Path.Combine(testDir, "session-origin-connections.json"));
string originWorkspaceIdentity = originWorkspaceVm.WorkspaceIdentity;
var sharedSessionConnectionId = Guid.NewGuid();
var localOriginConnection = new ConnectionNode { Id = sharedSessionConnectionId, Name = "Local origin", Protocol = "RDP", Host = "local.example.test" };
var sqlCollisionConnection = new ConnectionNode { Id = sharedSessionConnectionId, Name = "SQL collision", Protocol = "RDP", Host = "sql.example.test" };
originWorkspaceVm.ShowSqlReadOnlyWorkspace([sqlCollisionConnection], "OtherDatabase", "server-b|other-database");
string originReplacementWorkspaceIdentity = originWorkspaceVm.WorkspaceIdentity;
var lateLocalSession = originWorkspaceVm.AddRdpSession(localOriginConnection, sourceWorkspaceIdentity: originWorkspaceIdentity);
Check(lateLocalSession.SourceWorkspaceIdentity == originWorkspaceIdentity && originWorkspaceVm.FindSessionForConnection(sharedSessionConnectionId) is null,
    "A session finishing after a workspace switch retains its origin and cannot bind to a same-ID SQL record");
Check(!originWorkspaceVm.RecentlyUsed.Any(), "A late old-workspace session does not add its ID to the replacement SQL recent list");
var activeSqlSession = originWorkspaceVm.AddRdpSession(sqlCollisionConnection, sourceWorkspaceIdentity: originReplacementWorkspaceIdentity);
Check(ReferenceEquals(originWorkspaceVm.FindSessionForConnection(sharedSessionConnectionId), activeSqlSession),
    "Current-workspace session lookup still resolves the matching SQL connection session");
originWorkspaceVm.ReturnToLocalWorkspace();
Check(ReferenceEquals(originWorkspaceVm.FindSessionForConnection(sharedSessionConnectionId), lateLocalSession),
    "A late session remains available when the application returns to its source workspace");
var pathVm = new WorkspaceViewModel(Path.Combine(testDir, "folder-path-connections.json"));
var credentialCacheVm = new WorkspaceViewModel(Path.Combine(testDir, "transient-credential-connections.json"));
var transientGatewayConnection = credentialCacheVm.AddLocal("Gateway cache", "RDP", "remote.example.test");
credentialCacheVm.SetTransientGatewayPassword(transientGatewayConnection.Id, "gateway-only-fixture");
credentialCacheVm.Selected = transientGatewayConnection;
credentialCacheVm.UpdateSelected(transientGatewayConnection.Name, transientGatewayConnection.Protocol, transientGatewayConnection.Host,
    rdpOptions: transientGatewayConnection.RdpOptions with { GatewayHost = "new-gateway.example.test", GatewayUsage = RdpGatewayUsageMethod.Always });
Check(credentialCacheVm.GetTransientGatewayPassword(transientGatewayConnection.Id) is null,
    "Changing the effective RD Gateway target invalidates the cached transient gateway password");
credentialCacheVm.SetTransientGatewayPassword(transientGatewayConnection.Id, "gateway-workspace-fixture");
credentialCacheVm.ShowSqlWorkspace([new ConnectionNode { Name = "SQL root", Protocol = "Folder" }], "TransientCacheTest", writable: false, workspaceIdentity: "server-a|TransientCacheTest");
credentialCacheVm.ReturnToLocalWorkspace();
Check(credentialCacheVm.GetTransientGatewayPassword(transientGatewayConnection.Id) is null,
    "Switching away from and back to a local workspace clears its prior transient gateway credential");
var firstPathRoot = pathVm.AddLocal("Account One", "Folder", "");
pathVm.Selected = firstPathRoot;
var firstSharedFolder = pathVm.AddLocal("Shared", "Folder", "");
pathVm.Selected = null;
var secondPathRoot = pathVm.AddLocal("Account Two", "Folder", "");
pathVm.Selected = secondPathRoot;
var secondSharedFolder = pathVm.AddLocal("Shared", "Folder", "");
Check(pathVm.GetFolderDisplayPath(firstSharedFolder.Id).StartsWith("Account One", StringComparison.Ordinal) && pathVm.GetFolderDisplayPath(firstSharedFolder.Id).EndsWith("Shared", StringComparison.Ordinal) && pathVm.GetFolderDisplayPath(secondSharedFolder.Id).StartsWith("Account Two", StringComparison.Ordinal) && pathVm.GetFolderDisplayPath(secondSharedFolder.Id).EndsWith("Shared", StringComparison.Ordinal), "Folder destination labels distinguish duplicate names by their full hierarchy path");
pathVm.Search = "Account One";
Check(!pathVm.FilteredRoots.SelectMany(root => root.Children).Any(folder => folder.Id == secondSharedFolder.Id) && pathVm.AllRoots.SelectMany(root => root.Children).Any(folder => folder.Id == secondSharedFolder.Id), "The complete workspace retains valid move destinations outside a filtered tree view");
var searchMatch = new ConnectionNode { Name = "Edge Gateway", Protocol = "RDP", Host = "10.0.0.20", Port = 3390, Username = "ops-admin", Notes = "Critical production node" };
var searchMiss = new ConnectionNode { Name = "Build Worker", Protocol = "SSH", Host = "worker.internal", Username = "builder" };
var searchFolder = new ConnectionNode { Name = "Production", Protocol = "Folder", Children = new([searchMatch, searchMiss]) };
var emptySearchTree = ConnectionTreeProjection.Search([searchFolder], "   ");
var metadataSearchTree = ConnectionTreeProjection.Search([searchFolder], "OPS-ADMIN 3390 critical");
Check(ReferenceEquals(emptySearchTree.Single(), searchFolder), "An empty connection search keeps the original tree nodes");
Check(metadataSearchTree.Single().Id == searchFolder.Id && metadataSearchTree.Single().IsExpanded && metadataSearchTree.Single().Children.Single().Id == searchMatch.Id && ReferenceEquals(metadataSearchTree.Single().Children.Single(), searchMatch), "Metadata searches preserve matching connection IDs and only project the visible ancestor hierarchy");
Check(ConnectionTreeProjection.Search([searchFolder], "worker.internal").Single().Children.Single().Id == searchMiss.Id && searchFolder.Children.Count == 2, "Host searches retain the matching branch without mutating the saved folder hierarchy");
string originalConnectionCount = vm.ConnectionCount;
var originalRootIds = vm.AllRoots.Select(node => node.Id).ToArray();
var testSqlRoot = new ConnectionNode { Name = "SQL test folder", Protocol = "Folder" };
vm.ShowSqlReadOnlyWorkspace([testSqlRoot], "IsolatedTestDb");
Check(vm.IsSqlReadOnlyWorkspace && vm.FilteredRoots.Single().Id == testSqlRoot.Id, "SQL workspace replaces only the displayed tree with loaded SQL roots");
Check(vm.TreeHeading == "Connections" && vm.ConnectionCount == "0 connections", "Switching to SQL does not add a database-name or local-workspace label to the tree heading");
vm.ReturnToLocalWorkspace();
Check(!vm.IsSqlReadOnlyWorkspace && vm.ConnectionCount == originalConnectionCount && vm.AllRoots.Select(node => node.Id).SequenceEqual(originalRootIds), "Return to local restores the same local tree after SQL browsing");
Check(vm.SessionCount == "0 sessions", "Workspace starts with no session count");
var sessionSourceId = Guid.NewGuid();
var firstBoundSession = new ConnectionSession("first session", "RDP", "", sessionSourceId, vm.WorkspaceIdentity);
var latestBoundSession = new ConnectionSession("latest session", "RDP", "", sessionSourceId, vm.WorkspaceIdentity);
vm.Sessions.Add(firstBoundSession); vm.Sessions.Add(latestBoundSession);
Check(ReferenceEquals(vm.FindSessionForConnection(sessionSourceId), latestBoundSession) && vm.FindSessionForConnection(Guid.NewGuid()) is null, "Session actions resolve the newest tab for a saved connection and ignore unrelated sessions");
vm.Sessions.Clear();
vm.RegisterDetachedSession();
Check(vm.SessionCount == "1 session", "Detached sessions are included in the workspace count");
vm.UnregisterDetachedSession(); vm.UnregisterDetachedSession();
Check(vm.SessionCount == "0 sessions", "Closing detached sessions updates the count without allowing it below zero");
var sessionWorkspaceState = new SessionWorkspaceState();
var selectedSessionOne = new ConnectionSession("session one", "RDP", "", Guid.NewGuid(), "test");
var selectedSessionTwo = new ConnectionSession("session two", "RDP", "", Guid.NewGuid(), "test");
sessionWorkspaceState.Add(selectedSessionOne); sessionWorkspaceState.Add(selectedSessionTwo);
Check(sessionWorkspaceState.SessionCount == "2 sessions" && ReferenceEquals(sessionWorkspaceState.SelectedTab, selectedSessionTwo), "Session state selects newly added tabs and updates its count");
sessionWorkspaceState.Remove(selectedSessionTwo);
Check(ReferenceEquals(sessionWorkspaceState.SelectedTab, selectedSessionOne) && sessionWorkspaceState.SessionCount == "1 session", "Removing the selected session selects the most recent remaining tab");
sessionWorkspaceState.RegisterDetached(); sessionWorkspaceState.UnregisterDetached(); sessionWorkspaceState.UnregisterDetached();
Check(sessionWorkspaceState.SessionCount == "1 session", "Detached session accounting cannot underflow the embedded session count");
sessionWorkspaceState.Sessions.Clear();
Check(sessionWorkspaceState.SelectedTab is null && sessionWorkspaceState.SessionCount == "0 sessions", "Clearing embedded sessions resets selection and count");
var detachedRegistrySmoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var detachedRegistryThread = new Thread(() =>
{
    try
    {
        var detachedState = new SessionWorkspaceState();
        var registry = new DetachedSessionWindowRegistry(detachedState.RegisterDetached, detachedState.UnregisterDetached);
        Guid sharedDetachedConnectionId = Guid.NewGuid();
        var firstWorkspaceWindow = new System.Windows.Window();
        var secondWorkspaceWindow = new System.Windows.Window();
        registry.Track(firstWorkspaceWindow, sharedDetachedConnectionId, "SERVER-A|SHARED-DB");
        registry.Track(secondWorkspaceWindow, sharedDetachedConnectionId, "SERVER-B|SHARED-DB");
        Check(registry.Snapshot().Length == 2 &&
            registry.Find("SERVER-A|SHARED-DB", sharedDetachedConnectionId).SequenceEqual([firstWorkspaceWindow]) &&
            registry.Find("SERVER-B|SHARED-DB", sharedDetachedConnectionId).SequenceEqual([secondWorkspaceWindow]) &&
            detachedState.SessionCount == "2 sessions",
            "Detached windows are isolated by workspace and both contribute to the session count");
        registry.Untrack(firstWorkspaceWindow);
        registry.Untrack(firstWorkspaceWindow);
        Check(registry.Snapshot().SequenceEqual([secondWorkspaceWindow]) &&
            registry.Find("SERVER-A|SHARED-DB", sharedDetachedConnectionId).Length == 0 &&
            detachedState.SessionCount == "1 session",
            "Detached-window untracking is idempotent and removes only the matching workspace entry");
        secondWorkspaceWindow.Close();
        registry.Untrack(secondWorkspaceWindow);
        Check(registry.Snapshot().Length == 0 &&
            registry.Find("SERVER-B|SHARED-DB", sharedDetachedConnectionId).Length == 0 &&
            detachedState.SessionCount == "0 sessions",
            "Closing a detached window releases its registry entry and session count exactly once");
        var rejectedWindow = new System.Windows.Window();
        var showFailure = new InvalidOperationException("Injected detached-window show failure.");
        Guid rejectedConnectionId = Guid.NewGuid();
        int rejectedWindowResourcesReleased = 0;
        rejectedWindow.Closed += (_, _) => rejectedWindowResourcesReleased++;
        registry.Track(rejectedWindow, rejectedConnectionId, "SERVER-C|SHARED-DB");
        bool originalShowFailurePreserved = false;
        try
        {
            DetachedSessionWindowPresenter.Show(
                rejectedWindow,
                () => throw showFailure,
                registry.Untrack,
                _ => throw new Exception("Cleanup logging must not mask the original show failure."));
        }
        catch (InvalidOperationException exception) when (ReferenceEquals(exception, showFailure))
        {
            originalShowFailurePreserved = true;
        }
        Check(originalShowFailurePreserved && registry.Snapshot().Length == 0 &&
            registry.Find("SERVER-C|SHARED-DB", rejectedConnectionId).Length == 0 &&
            rejectedWindowResourcesReleased == 1 && detachedState.SessionCount == "0 sessions",
            "An injected detached-window show failure closes the window, releases its resources and untracks it without masking the original failure");
        detachedRegistrySmoke.SetResult();
    }
    catch (Exception exception) { detachedRegistrySmoke.SetException(exception); }
});
detachedRegistryThread.SetApartmentState(ApartmentState.STA);
detachedRegistryThread.Start();
await detachedRegistrySmoke.Task;
var activeSessionWorkspace = new SessionWorkspaceState();
var activeSessionConnectionId = Guid.NewGuid();
var disconnectedSessionForConnection = new ConnectionSession("disconnected", "RDP", "", activeSessionConnectionId, "test") { IsRdpDisconnected = true };
var preparingSessionForConnection = new ConnectionSession("preparing", "RDP", "", activeSessionConnectionId, "test") { IsPreparingRdp = true };
activeSessionWorkspace.Add(disconnectedSessionForConnection); activeSessionWorkspace.Add(preparingSessionForConnection);
Check(ReferenceEquals(activeSessionWorkspace.FindActiveForConnection(activeSessionConnectionId, "test"), preparingSessionForConnection), "A preparing RDP session is reused instead of starting a duplicate connection");
preparingSessionForConnection.IsPreparingRdp = false;
preparingSessionForConnection.IsRdpDisconnected = true;
Check(activeSessionWorkspace.FindActiveForConnection(activeSessionConnectionId, "test") is null, "Disconnected RDP tabs remain eligible for a fresh reconnect");
Check(IsProtectedFile(Path.Combine(testDir, "connections.json")) && !File.ReadAllText(Path.Combine(testDir, "connections.json")).Contains("Application Server 01"), "Connection metadata is protected with current-user DPAPI");
var duplicateVm = new WorkspaceViewModel(Path.Combine(testDir, "duplicate-connections.json"));
EnsureSampleConnectionsForTest(duplicateVm);
var testSshOptions = new SshConnectionOptions(45, 0, "vt100", 132, 48);
var folderSshOptions = new SshConnectionOptions(55, 12, "screen-256color", 100, 32);
var originalFolder = duplicateVm.FilteredRoots.Single(node => node.Name == "Production");
duplicateVm.Selected = originalFolder;
duplicateVm.UpdateSelectedFolder(originalFolder.Name, originalFolder.DefaultPort, originalFolder.DefaultUsername, defaultSshOptions: testSshOptions);
var originalSubtree = FlattenNodes([originalFolder]).ToArray();
duplicateVm.Selected = originalFolder;
Check(duplicateVm.DuplicateCommand.CanExecute(null), "Folders can be duplicated from the selected item command");
duplicateVm.DuplicateCommand.Execute(null);
var copiedFolder = duplicateVm.FilteredRoots.Single(node => node.Name == "Production copy");
var copiedSubtree = FlattenNodes([copiedFolder]).ToArray();
Check(copiedSubtree.Length == originalSubtree.Length && copiedSubtree.Select(node => node.Id).Intersect(originalSubtree.Select(node => node.Id)).Count() == 0, "Folder duplication preserves the full hierarchy with fresh identifiers");
Check(copiedFolder.Children.Select(node => node.Name).SequenceEqual(originalFolder.Children.Select(node => node.Name)), "Folder duplication preserves child order and settings");
Check(copiedFolder.DefaultSshOptions == originalFolder.DefaultSshOptions, "Folder duplication preserves SSH defaults");
var originalSsh = originalSubtree.Single(node => !node.IsFolder && node.Protocol == "SSH" && node.Name == "Gateway 01");
var copiedSsh = copiedSubtree.Single(node => !node.IsFolder && node.Protocol == "SSH" && node.Name == originalSsh.Name);
Check(WindowsCredentialStore.GetTarget(originalSsh) != WindowsCredentialStore.GetTarget(copiedSsh), "Duplicated connections never inherit Windows Credential Manager targets");
duplicateVm.Selected = originalFolder;
duplicateVm.DuplicateCommand.Execute(null);
Check(duplicateVm.FilteredRoots.Any(node => node.Name == "Production copy (2)"), "Repeated folder duplication generates a unique sibling name");
var templatePath = Path.Combine(testDir, "templates.json");
var templateRepository = new LocalTemplateRepository(templatePath);
var template = new ConnectionTemplate { Name = "SSH standard", Protocol = "SSH", Port = 22, PortMode = TemplateFieldMode.Fixed, SshOptions = testSshOptions };
templateRepository.Save([template]);
Check(templateRepository.Load().Single() == template, "Templates persist independently across repository instances");
var optionalHostTemplate = template with { Host = "", HostMode = TemplateFieldMode.PromptOptional };
var optionalHostTemplatePath = Path.Combine(testDir, "optional-host-template.json");
File.WriteAllText(optionalHostTemplatePath, System.Text.Json.JsonSerializer.Serialize(new[] { optionalHostTemplate }));
var normalizedHostTemplate = new LocalTemplateRepository(optionalHostTemplatePath, protect: false, migrateLegacy: false).Load().Single();
Check(normalizedHostTemplate.HostMode == TemplateFieldMode.PromptRequired, "Legacy optional-host templates normalize to required host prompting");
Check(LocalTemplateRepository.MergeImported([], [optionalHostTemplate]).Single().HostMode == TemplateFieldMode.PromptRequired, "Imported optional-host templates normalize to required host prompting");
try { LocalTemplateRepository.ValidateAll([optionalHostTemplate]); throw new Exception("A connection template accepted optional host behavior"); } catch (InvalidDataException) { }
Check(testSshOptions.IsValid() && !new SshConnectionOptions(0).IsValid() && !new SshConnectionOptions(TerminalType: "invalid terminal").IsValid(), "SSH transport settings validate safe timeout, keep-alive and terminal values");
var editedTemplate = template with { Name = "SSH revised" };
templateRepository.Save([editedTemplate]);
Check(new LocalTemplateRepository(templatePath).Load().Single().Name == "SSH revised", "Template edits persist");
Check(IsProtectedFile(templatePath) && IsProtectedFile(templatePath + ".bak") && !File.ReadAllText(templatePath + ".bak").Contains("SSH standard"), "Local template records and backups are protected while retaining the previous version");
try { templateRepository.Save([template, template]); throw new Exception("Duplicate template IDs were accepted"); } catch (InvalidDataException) { }
try { templateRepository.Save([template, template with { Id = Guid.NewGuid(), Name = "ssh STANDARD" }]); throw new Exception("Duplicate template names were accepted"); } catch (InvalidDataException) { }
var importedTemplates = LocalTemplateRepository.MergeImported([template], [template with { Id = Guid.NewGuid() }, template with { Id = Guid.NewGuid() }]);
Check(importedTemplates.Select(t => t.Name).SequenceEqual(["SSH standard", "SSH standard (2)", "SSH standard (3)"]), "Template import resolves case-insensitive name collisions predictably");
Check(importedTemplates.Select(t => t.Id).Distinct().Count() == 3 && importedTemplates[0].Id == template.Id, "Template import assigns new identities without replacing existing templates");
var templateExportPath = Path.Combine(testDir, "templates-export.json");
var templateExport = new LocalTemplateRepository(templateExportPath, protect: false, migrateLegacy: false);
templateExport.Save([template]);
var exportedTemplate = templateExport.Load().Single();
Check(exportedTemplate.Name == template.Name && exportedTemplate.Protocol == template.Protocol && exportedTemplate.Port == template.Port && !File.ReadAllText(templateExportPath).Contains("Password", StringComparison.OrdinalIgnoreCase), "Template export round-trips supported values without password fields");
try { templateRepository.Save([template with { Port = 70000 }]); throw new Exception("Invalid template port was accepted"); } catch (InvalidDataException) { }
try { templateRepository.Save([template with { Protocol = null! }]); throw new Exception("Null template protocol was accepted"); } catch (InvalidDataException) { }
try { templateRepository.Save([template with { HostKeyFingerprint = "not-a-fingerprint" }]); throw new Exception("Malformed SSH template fingerprint was accepted"); } catch (InvalidDataException) { }
try { templateRepository.Save([template with { Protocol = "RDP", HostKeyFingerprint = new string('A', 64) }]); throw new Exception("An SSH fingerprint was accepted on an RDP template"); } catch (InvalidDataException) { }
File.WriteAllText(Path.Combine(testDir, "unsafe-template.json"), "[{\"Name\":\"bad\",\"Password\":\"secret\"}]");
try { new LocalTemplateRepository(Path.Combine(testDir, "unsafe-template.json")).Load(); throw new Exception("Template with an unknown password field was accepted"); } catch (System.Text.Json.JsonException) { }
var templateVm = new WorkspaceViewModel(Path.Combine(testDir, "template-connections.json"));
EnsureSampleConnectionsForTest(templateVm);
var recycleVm = new WorkspaceViewModel(Path.Combine(testDir, "recycle-connections.json"));
EnsureSampleConnectionsForTest(recycleVm);
var firstRecycle = recycleVm.AllRoots.First().Children.First().Children.First();
var secondRecycle = recycleVm.AllRoots.Skip(1).First().Children.First();
recycleVm.Selected = firstRecycle; Check(recycleVm.DeleteSelected(), "First item moves to Recycle Bin");
recycleVm.Selected = secondRecycle; Check(recycleVm.DeleteSelected(), "Second item moves to Recycle Bin");
Check(recycleVm.RecycledItems.Count == 2, "Recycle Bin exposes all recoverable items");
Check(IsProtectedFile(Path.Combine(testDir, "recycle-connections.json.recycle.json")), "Recycle Bin metadata is protected at rest");
Check(recycleVm.RestoreItem(firstRecycle.Id) && recycleVm.FindById(firstRecycle.Id) is not null, "An arbitrary recycled item restores to its source folder");
var recycleRestart = new WorkspaceViewModel(Path.Combine(testDir, "recycle-connections.json"));
Check(recycleRestart.RecycledItems.Single().Id == secondRecycle.Id, "Remaining Recycle Bin item persists across restart");
var bulkRecyclePath = Path.Combine(testDir, "bulk-recycle-connections.json");
var bulkRecycleVm = new WorkspaceViewModel(bulkRecyclePath);
EnsureSampleConnectionsForTest(bulkRecycleVm);
var bulkDuplicateRecords = FlattenNodes(bulkRecycleVm.AllRoots).Where(node => !node.IsFolder).Take(3).ToArray();
Check(bulkDuplicateRecords.Length == 3, "Bulk duplicate removal fixture has enough connection records");
bulkDuplicateRecords[1].Host = bulkDuplicateRecords[0].Host;
bulkDuplicateRecords[2].Host = bulkDuplicateRecords[0].Host;
int bulkRemovedCount = bulkRecycleVm.DeleteConnectionsToRecycleBin([bulkDuplicateRecords[1].Id, bulkDuplicateRecords[2].Id]);
Check(bulkRemovedCount == 2 && bulkRecycleVm.FindById(bulkDuplicateRecords[0].Id) is not null &&
      bulkRecycleVm.FindById(bulkDuplicateRecords[1].Id) is null && bulkRecycleVm.FindById(bulkDuplicateRecords[2].Id) is null &&
      bulkRecycleVm.RecycledItems.Count == 2,
    "Bulk local duplicate removal keeps the first record and moves each selected duplicate to the Recycle Bin in one save");
var bulkRecycleRestart = new WorkspaceViewModel(bulkRecyclePath);
Check(bulkRecycleRestart.RecycledItems.Count == 2 &&
      bulkRecycleRestart.RecycledItems.Select(node => node.Id).ToHashSet().SetEquals([bulkDuplicateRecords[1].Id, bulkDuplicateRecords[2].Id]) &&
      bulkRecycleRestart.RestoreItem(bulkDuplicateRecords[1].Id) && bulkRecycleRestart.FindById(bulkDuplicateRecords[1].Id) is not null,
    "Bulk local duplicate removal persists across restart and individual duplicates remain restorable");
var failedSavePath = Path.Combine(testDir, "failed-save-connections.json");
var failedSaveWorkspace = new WorkspaceViewModel(failedSavePath);
EnsureSampleConnectionsForTest(failedSaveWorkspace);
var failedSaveVictim = failedSaveWorkspace.AllRoots.First().Children.First().Children.First();
int failedSaveActivityBeforeFailure = failedSaveWorkspace.Activity.Count;
byte[] savedTreeBeforeFailure = File.ReadAllBytes(failedSavePath);
string failedSaveRecyclePath = failedSavePath + ".recycle.json";
File.Delete(failedSaveRecyclePath);
Directory.CreateDirectory(failedSaveRecyclePath); // Force the second file replacement to fail after the connection list is staged.
failedSaveWorkspace.Selected = failedSaveVictim;
try { failedSaveWorkspace.DeleteSelected(); throw new Exception("A delete reported success when recycle metadata could not be committed"); }
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
Check(failedSaveWorkspace.FindById(failedSaveVictim.Id) is not null && failedSaveWorkspace.RecycledItems.Count == 0 && failedSaveWorkspace.Activity.Count == failedSaveActivityBeforeFailure,
    "A failed delete commit restores the in-memory tree and does not record a false recycle action");
Check(File.ReadAllBytes(failedSavePath).SequenceEqual(savedTreeBeforeFailure) && !File.Exists(failedSavePath + ".txn-rollback"),
    "A failed recycle-file replacement rolls the connection file back and cleans temporary recovery copies");
var interruptedSavePath = Path.Combine(testDir, "interrupted-save-connections.json");
var interruptedSaveWorkspace = new WorkspaceViewModel(interruptedSavePath);
EnsureSampleConnectionsForTest(interruptedSaveWorkspace);
var interruptedSaveVictim = interruptedSaveWorkspace.AllRoots.First().Children.First().Children.First();
interruptedSaveWorkspace.Selected = interruptedSaveVictim;
Check(interruptedSaveWorkspace.DeleteSelected(), "Interrupted-save fixture creates a paired connection and recycle store");
string interruptedRecyclePath = interruptedSavePath + ".recycle.json";
byte[] interruptedRootBefore = File.ReadAllBytes(interruptedSavePath);
byte[] interruptedRecycleBefore = File.ReadAllBytes(interruptedRecyclePath);
File.Copy(interruptedSavePath, interruptedSavePath + ".txn-rollback", true);
File.Copy(interruptedRecyclePath, interruptedRecyclePath + ".txn-rollback", true);
var interruptedRoots = System.Text.Json.JsonSerializer.Deserialize<List<ConnectionNode>>(ProtectedStoreFile.Read(interruptedSavePath))!;
interruptedRoots[0].Name = "Partially committed root";
ProtectedStoreFile.Write(interruptedSavePath, System.Text.Json.JsonSerializer.Serialize(interruptedRoots));
ProtectedStoreFile.Write(interruptedSavePath + ".txn", "{\"Version\":1,\"HadConnections\":true,\"HadRecycleBin\":true,\"Committed\":false}");
var recoveredInterruptedSave = new WorkspaceViewModel(interruptedSavePath);
Check(File.ReadAllBytes(interruptedSavePath).SequenceEqual(interruptedRootBefore) &&
      File.ReadAllBytes(interruptedRecyclePath).SequenceEqual(interruptedRecycleBefore) &&
      recoveredInterruptedSave.AllRoots.First().Name != "Partially committed root",
    "Startup recovery rolls both protected stores back after a process stops between file replacements");
Check(!File.Exists(interruptedSavePath + ".txn") && !File.Exists(interruptedSavePath + ".txn-rollback") &&
      !File.Exists(interruptedRecyclePath + ".txn-rollback"),
    "Successful interrupted-save recovery clears its journal and rollback files");
var committedSavePath = Path.Combine(testDir, "committed-journal-connections.json");
var committedSaveWorkspace = new WorkspaceViewModel(committedSavePath);
EnsureSampleConnectionsForTest(committedSaveWorkspace);
var committedSaveVictim = committedSaveWorkspace.AllRoots.First().Children.First().Children.First();
committedSaveWorkspace.Selected = committedSaveVictim;
Check(committedSaveWorkspace.DeleteSelected(), "Committed-journal fixture creates a paired connection and recycle store");
string committedRecyclePath = committedSavePath + ".recycle.json";
File.Copy(committedSavePath, committedSavePath + ".txn-rollback", true);
File.Copy(committedRecyclePath, committedRecyclePath + ".txn-rollback", true);
var committedRoots = System.Text.Json.JsonSerializer.Deserialize<List<ConnectionNode>>(ProtectedStoreFile.Read(committedSavePath))!;
committedRoots[0].Name = "Committed root";
ProtectedStoreFile.Write(committedSavePath, System.Text.Json.JsonSerializer.Serialize(committedRoots));
ProtectedStoreFile.Write(committedSavePath + ".txn", "{\"Version\":1,\"HadConnections\":true,\"HadRecycleBin\":true,\"Committed\":true}");
var recoveredCommittedSave = new WorkspaceViewModel(committedSavePath);
Check(recoveredCommittedSave.AllRoots.First().Name == "Committed root" && File.Exists(committedRecyclePath) &&
      !File.Exists(committedSavePath + ".txn") && !File.Exists(committedSavePath + ".txn-rollback") &&
      !File.Exists(committedRecyclePath + ".txn-rollback"),
    "Recovery keeps a fully committed store pair and cleans its journal copies");
var backupJournalWorkspace = Path.Combine(testDir, "backup-journal-collision-workspace");
Directory.CreateDirectory(backupJournalWorkspace);
var backupJournalConnections = Path.Combine(backupJournalWorkspace, "connections.json");
var backupJournalWorkspaceVm = new WorkspaceViewModel(backupJournalConnections);
EnsureSampleConnectionsForTest(backupJournalWorkspaceVm);
var backupJournalVictim = backupJournalWorkspaceVm.AllRoots.First().Children.First().Children.First();
backupJournalWorkspaceVm.Selected = backupJournalVictim;
Check(backupJournalWorkspaceVm.DeleteSelected(), "Backup journal-collision fixture creates the connection and recycle stores");
string backupJournalRecycle = backupJournalConnections + ".recycle.json";
byte[] backupJournalOriginalConnections = File.ReadAllBytes(backupJournalConnections);
byte[] backupJournalOriginalRecycle = File.ReadAllBytes(backupJournalRecycle);
string backupJournalConnectionsRollback = backupJournalConnections + ".txn-rollback";
string backupJournalRecycleRollback = backupJournalRecycle + ".txn-rollback";
string backupJournalPath = backupJournalConnections + ".txn";
File.Copy(backupJournalConnections, backupJournalConnectionsRollback, true);
File.Copy(backupJournalRecycle, backupJournalRecycleRollback, true);
var backupPartiallyCommittedRoots = System.Text.Json.JsonSerializer.Deserialize<List<ConnectionNode>>(ProtectedStoreFile.Read(backupJournalConnections))!;
backupPartiallyCommittedRoots[0].Name = "Partially committed before backup";
ProtectedStoreFile.Write(backupJournalConnections, System.Text.Json.JsonSerializer.Serialize(backupPartiallyCommittedRoots));
ProtectedStoreFile.Write(backupJournalPath, "{\"Version\":1,\"HadConnections\":true,\"HadRecycleBin\":true,\"Committed\":false}");
byte[] backupJournalBytesBeforeAttempt = File.ReadAllBytes(backupJournalPath);
try
{
    WorkspaceBackupService.Create(backupJournalWorkspace, backupJournalPath);
    throw new Exception("Backup creation overwrote a pending local-save recovery journal");
}
catch (ArgumentException) { }
Check(File.ReadAllBytes(backupJournalPath).SequenceEqual(backupJournalBytesBeforeAttempt) &&
      File.ReadAllBytes(backupJournalConnectionsRollback).SequenceEqual(backupJournalOriginalConnections) &&
      File.ReadAllBytes(backupJournalRecycleRollback).SequenceEqual(backupJournalOriginalRecycle),
    "A backup destination colliding with a pending save journal is rejected before changing recovery files");
var recoveredBackupJournalWorkspace = new WorkspaceViewModel(backupJournalConnections);
Check(File.ReadAllBytes(backupJournalConnections).SequenceEqual(backupJournalOriginalConnections) &&
      File.ReadAllBytes(backupJournalRecycle).SequenceEqual(backupJournalOriginalRecycle) &&
      recoveredBackupJournalWorkspace.AllRoots.First().Name != "Partially committed before backup" &&
      !File.Exists(backupJournalPath) && !File.Exists(backupJournalConnectionsRollback) && !File.Exists(backupJournalRecycleRollback),
    "Rejected backup collision leaves the interrupted local-save journal able to restore the original pair");
var unsafeRecoveryPath = Path.Combine(testDir, "unrecoverable-journal-connections.json");
_ = new WorkspaceViewModel(unsafeRecoveryPath);
byte[] unsafeRecoveryOriginal = File.ReadAllBytes(unsafeRecoveryPath);
ProtectedStoreFile.Write(unsafeRecoveryPath + ".txn", "{}");
var unsafeRecoveryWorkspace = new WorkspaceViewModel(unsafeRecoveryPath);
try { unsafeRecoveryWorkspace.AddLocal("Must remain read-only", "RDP", "blocked.example.test"); throw new Exception("An unrecoverable workspace allowed a local write"); }
catch (IOException) { }
Check(!unsafeRecoveryWorkspace.StorageWritable && unsafeRecoveryWorkspace.StorageWarning?.Contains("recovery", StringComparison.OrdinalIgnoreCase) == true &&
      File.ReadAllBytes(unsafeRecoveryPath).SequenceEqual(unsafeRecoveryOriginal) && File.Exists(unsafeRecoveryPath + ".txn"),
    "An invalid recovery journal fails closed without overwriting original files or discarding the journal");
var destination = templateVm.FilteredRoots.First();
Check(destination.IsExpanded, "Root folders start expanded for navigation");
templateVm.SetExpandedRecursively(destination.Id, false);
Check(!destination.IsExpanded && destination.Children.Where(n => n.IsFolder).All(n => !n.IsExpanded), "Folder collapse applies to descendants");
templateVm.SetExpandedRecursively(destination.Id, true);
templateVm.Selected = destination;
try { templateVm.UpdateSelectedFolder(new string('F', 257), 2222, "bad"); throw new Exception("Overlong folder name was accepted"); } catch (ArgumentException) { }
Check(destination.Name == "Production", "Rejected folder property edit leaves the original folder unchanged");
templateVm.UpdateSelectedFolder(destination.Name, 2222, "folder-user");
var inheritedFolderRdp = new RdpConnectionOptions("CONTOSO", 1920, 1080, 16, true, false, true,
    "gateway.example.test", RdpGatewayUsageMethod.Always, RdpGatewayAuthentication.Any,
    RdpAudioRedirection.Disabled, true, false, true, SmartSizing: true, ServerAuthenticationLevel: RdpServerAuthenticationLevel.Warn);
templateVm.UpdateSelectedFolder(destination.Name, 2222, "folder-user", inheritedFolderRdp, folderSshOptions);
try { templateVm.UpdateSelectedFolder(destination.Name, 2222, "folder-user", inheritedFolderRdp with { DesktopHeight = 0 }); throw new Exception("Unpaired inherited RDP dimensions were accepted"); } catch (ArgumentException) { }
Check(destination.DefaultRdpOptions == inheritedFolderRdp, "Rejected folder RDP defaults leave existing inheritance unchanged");
try { templateVm.UpdateSelectedFolder(destination.Name, 2222, "folder-user", inheritedFolderRdp, folderSshOptions with { ConnectionTimeoutSeconds = 0 }); throw new Exception("Invalid folder SSH defaults were accepted"); } catch (ArgumentException) { }
Check(destination.DefaultSshOptions == folderSshOptions, "Rejected folder SSH defaults leave existing settings unchanged");
templateVm.SaveViewState();
Check(IsProtectedFile(Path.Combine(testDir, "template-connections.json.view.json")), "Tree view preferences are protected at rest");
var restoredTree = new WorkspaceViewModel(Path.Combine(testDir, "template-connections.json"));
Check(restoredTree.FindById(destination.Id)?.IsExpanded == true && restoredTree.Selected?.Id == destination.Id, "Expanded folders and selection persist separately from connection data");
Check(restoredTree.FindById(destination.Id)?.DefaultRdpOptions == inheritedFolderRdp, "Folder RDP inheritance persists across restart");
Check(restoredTree.FindById(destination.Id)?.DefaultSshOptions == folderSshOptions, "Folder SSH defaults persist across restart");
Check(!File.ReadAllText(Path.Combine(testDir, "template-connections.json.view.json")).Contains("Password", StringComparison.OrdinalIgnoreCase), "Tree view state contains no credentials");
var inheriting = template with { PortMode = TemplateFieldMode.Inherit, UsernameMode = TemplateFieldMode.Inherit };
var created = templateVm.CreateFromTemplate(inheriting, destination.Id, "Created", "created.example.test");
Check(destination.Children.Any(n => n.Id == created.Id) && templateVm.Selected == created, "Template creation targets and selects the chosen folder's connection");
Check(templateVm.GetEffectiveSettings(created.Id) is { Port: 2222, Username: "folder-user" }, "Template inheritance resolves folder defaults");
var promptedSshTemplate = template with { SshOptionsMode = TemplateFieldMode.PromptRequired };
try { templateVm.CreateFromTemplate(promptedSshTemplate, destination.Id, "Missing SSH settings", "missing-ssh.example.test"); throw new Exception("Required SSH settings prompt was skipped"); } catch (ArgumentException) { }
var configuredSshNode = templateVm.CreateFromTemplate(promptedSshTemplate, destination.Id, "Configured SSH", "configured-ssh.example.test", sshOptions: testSshOptions with { TerminalRows = 52 });
var configuredSshSettings = testSshOptions with { TerminalRows = 52 };
Check(configuredSshNode.SshOptions == configuredSshSettings, "Prompted SSH template settings are applied to a new connection");
Check(new WorkspaceViewModel(Path.Combine(testDir, "template-connections.json")).FindById(configuredSshNode.Id)?.SshOptions == configuredSshSettings, "SSH transport and terminal settings persist across workspace restart");
templateVm.Selected = configuredSshNode;
templateVm.DuplicateCommand.Execute(null);
Check(templateVm.Selected!.SshOptions == configuredSshNode.SshOptions, "SSH transport and terminal settings are preserved when duplicating a connection");
var inheritedSshTemplate = template with { SshOptionsMode = TemplateFieldMode.Inherit };
var inheritedSshNode = templateVm.CreateFromTemplate(inheritedSshTemplate, destination.Id, "Inherited SSH", "inherited-ssh.example.test");
Check(inheritedSshNode.SshOptions == folderSshOptions && inheritedSshNode.InheritSshOptions && templateVm.GetEffectiveSshOptions(inheritedSshNode.Id) == folderSshOptions, "SSH template inheritance applies the nearest folder defaults");
templateVm.Selected = inheritedSshNode;
templateVm.UpdateSelected(inheritedSshNode.Name, inheritedSshNode.Protocol, inheritedSshNode.Host, sshOptions: testSshOptions, inheritSshOptions: false);
Check(!inheritedSshNode.InheritSshOptions && templateVm.GetEffectiveSshOptions(inheritedSshNode.Id) == testSshOptions, "A connection can override inherited SSH terminal settings");
templateVm.Selected = destination;
templateVm.UpdateSelectedFolder(destination.Name, 2222, "folder-user", inheritedFolderRdp, clearSshDefaults: true);
Check(destination.DefaultSshOptions is null, "Folder properties can clear inherited SSH defaults");
var createdHostBeforeInvalidEdit = created.Host;
templateVm.Selected = created;
try { templateVm.UpdateSelected(new string('N', 257), "SSH", "changed.example.test"); throw new Exception("An overlong connection name was accepted"); } catch (ArgumentException) { }
Check(created.Name == "Created" && created.Host == createdHostBeforeInvalidEdit, "Rejected connection edits leave the original record unchanged");
var second = templateVm.CreateFromTemplate(template, destination.Id, "Second", "second.example.test");
Check(created.Id != second.Id && templateVm.GetEffectiveSettings(second.Id)?.Port == 22, "Template creations have unique IDs and fixed values override inheritance");
templateRepository.Save([template with { Host = "changed.example.test", HostMode = TemplateFieldMode.Fixed }]);
Check(created.Host == "created.example.test" && second.Host == "second.example.test", "Editing a template does not mutate existing independent connections");
var rdpTemplate = new ConnectionTemplate { Name = "RDP standard", Protocol = "RDP", IsDefault = true, RdpOptions = new RdpConnectionOptions("CONTOSO", 1920, 1080, 24, true, false, true,
    "rdgateway.example.test", RdpGatewayUsageMethod.Always, RdpGatewayAuthentication.Password,
    RdpAudioRedirection.PlayOnRemote, true, true, false, SmartSizing: true) };
templateRepository.Save([rdpTemplate]);
Check(new LocalTemplateRepository(templatePath).Load().Single() is { IsDefault: true } savedRdpTemplate && savedRdpTemplate.RdpOptions == rdpTemplate.RdpOptions, "RDP options and default-template preference persist in local templates");
var importedDefaultTemplates = LocalTemplateRepository.MergeImported([rdpTemplate], [template with { IsDefault = true }]);
Check(importedDefaultTemplates.Single(item => item.Name == rdpTemplate.Name).IsDefault && !importedDefaultTemplates.Single(item => item.Protocol == "SSH").IsDefault, "Import preserves the existing default template and clears conflicting imported defaults");
try { LocalTemplateRepository.ValidateAll([rdpTemplate, rdpTemplate with { Id = Guid.NewGuid(), Name = "Second default" }]); throw new Exception("Multiple default templates were accepted"); } catch (InvalidDataException) { }
var rdpNode = templateVm.CreateFromTemplate(rdpTemplate, destination.Id, "RDP host", "rdp.example.test");
Check(rdpNode.RdpOptions == rdpTemplate.RdpOptions && !rdpNode.InheritRdpOptions && templateVm.GetEffectiveRdpOptions(rdpNode.Id) == rdpTemplate.RdpOptions, "Fixed RDP template settings override folder defaults");
Check(rdpNode.RdpOptions.GatewayHost == "rdgateway.example.test" && rdpNode.RdpOptions.AudioRedirection == RdpAudioRedirection.PlayOnRemote && rdpNode.RdpOptions.RedirectMicrophone && rdpNode.RdpOptions.EnableNetworkLevelAuthentication && !rdpNode.RdpOptions.UseMultipleMonitors, "Gateway, audio, microphone, NLA and monitor options persist on fixed RDP profiles");
Check(rdpNode.RdpOptions.SmartSizing && templateVm.GetEffectiveRdpOptions(rdpNode.Id)?.SmartSizing == true, "mRemoteNG SmartSize behavior persists through fixed RDP templates and connections");
var inheritedRdpTemplate = rdpTemplate with { RdpOptions = rdpTemplate.RdpOptions with { SmartSizing = false }, RdpOptionsMode = TemplateFieldMode.Inherit };
var inheritedRdpNode = templateVm.CreateFromTemplate(inheritedRdpTemplate, destination.Id, "Inherited RDP", "inherited.example.test");
Check(inheritedRdpNode.RdpOptions == inheritedFolderRdp && templateVm.GetEffectiveRdpOptions(inheritedRdpNode.Id) == inheritedFolderRdp && templateVm.GetEffectiveRdpOptions(inheritedRdpNode.Id) is { GatewayHost: "gateway.example.test", SmartSizing: true, ServerAuthenticationLevel: RdpServerAuthenticationLevel.Warn }, "RDP template inheritance resolves SmartSize, gateway, audio and security defaults from the nearest folder");
var mixedRdpTemplate = rdpTemplate with { RdpDomainMode = TemplateFieldMode.PromptRequired, RdpColorDepthMode = TemplateFieldMode.Inherit, RdpSecurityMode = TemplateFieldMode.Inherit };
try { templateVm.CreateFromTemplate(mixedRdpTemplate, destination.Id, "Missing prompted domain", "missing-domain.example.test"); throw new Exception("Required RDP domain prompt was skipped"); } catch (ArgumentException) { }
var mixedRdpNode = templateVm.CreateFromTemplate(mixedRdpTemplate, destination.Id, "Mixed RDP modes", "mixed.example.test", rdpOptions: new RdpConnectionOptions("PROMPTED", 1280, 720, 32, false, false, false));
Check(mixedRdpNode.RdpOptions.Domain == "PROMPTED" && mixedRdpNode.RdpOptions.DesktopWidth == 1920 && templateVm.GetEffectiveRdpOptions(mixedRdpNode.Id) is { ColorDepth: 16, ServerAuthenticationLevel: RdpServerAuthenticationLevel.Warn } && !mixedRdpNode.InheritRdpOptions, "Per-field RDP modes combine prompt, fixed, and inherited values independently");
templateVm.Selected = mixedRdpNode;
templateVm.UpdateSelected("Mixed RDP modes edited", mixedRdpNode.Protocol, mixedRdpNode.Host);
Check(mixedRdpNode.InheritRdpColorDepth && !mixedRdpNode.InheritRdpDisplay && templateVm.GetEffectiveRdpOptions(mixedRdpNode.Id)?.ColorDepth == 16, "Editing unrelated connection properties preserves mixed RDP inheritance");
var changedFolderRdp = inheritedFolderRdp with { ColorDepth = 24 };
templateVm.Selected = destination;
templateVm.UpdateSelectedFolder(destination.Name, 2222, "folder-user", changedFolderRdp);
Check(templateVm.GetEffectiveRdpOptions(mixedRdpNode.Id) is { ColorDepth: 24, DesktopWidth: 1920, ServerAuthenticationLevel: RdpServerAuthenticationLevel.Warn }, "Per-field inherited RDP settings follow later folder default changes while fixed fields stay explicit");
templateVm.UpdateSelectedFolder(destination.Name, 2222, "folder-user", inheritedFolderRdp);
var promptedRdpTemplate = rdpTemplate with { RdpOptionsMode = TemplateFieldMode.PromptRequired };
try { templateVm.CreateFromTemplate(promptedRdpTemplate, destination.Id, "Missing RDP review", "missing.example.test"); throw new Exception("Required RDP settings were not prompted"); } catch (ArgumentException) { }
var promptedRdpOptions = new RdpConnectionOptions("FABRIKAM", 1600, 900, 32, true, true, false);
var promptedRdpNode = templateVm.CreateFromTemplate(promptedRdpTemplate, destination.Id, "Prompted RDP", "prompted.example.test", rdpOptions: promptedRdpOptions);
Check(promptedRdpNode.RdpOptions == promptedRdpOptions, "Prompted RDP settings are validated and saved to the independent connection");
var promptedGatewayTemplate = rdpTemplate with { RdpGatewayMode = TemplateFieldMode.PromptRequired };
try { templateVm.CreateFromTemplate(promptedGatewayTemplate, destination.Id, "Missing gateway", "missing-gateway.example.test", rdpOptions: rdpTemplate.RdpOptions with { GatewayHost = "" }); throw new Exception("Required gateway host prompt was skipped"); } catch (ArgumentException) { }
Check(!new RdpConnectionOptions(GatewayUsage: RdpGatewayUsageMethod.Always).IsValid(), "An enabled gateway without a host is invalid before session launch");
Check(new[] { ("Colors256", 8), ("Colors15Bit", 15), ("Colors16Bit", 16), ("Colors24Bit", 24), ("Colors32Bit", 32) }
    .All(value => RdpOptionChoices.ParseMRemoteColorDepth(value.Item1) == value.Item2) &&
    RdpOptionChoices.ColorDepth.Length == 5 && new RdpConnectionOptions(ColorDepth: 8).IsValid() && new RdpConnectionOptions(ColorDepth: 15).IsValid(),
    "mRemoteNG's five RDP colour depths map to valid Remote Desktop ActiveX settings");
Check(RdpOptionChoices.ParseMRemoteResolution("Res1600x900") == (1600, 900) &&
    RdpOptionChoices.ParseMRemoteResolution("SmartSize") == (0, 0) && RdpOptionChoices.IsMRemoteSmartSizing("SmartSize") && RdpOptionChoices.ParseMRemoteResolution("Res99999x900") == (0, 0),
    "mRemoteNG fixed RDP sizes are retained while dynamic or unsafe sizes use the control's viewport default");
try { templateRepository.Save([rdpTemplate with { RdpOptions = rdpTemplate.RdpOptions with { GatewayHost = "" } }]); throw new Exception("A fixed gateway template without a host was accepted"); } catch (InvalidDataException) { }
var optionalRdpTemplate = rdpTemplate with { RdpOptionsMode = TemplateFieldMode.PromptOptional };
Check(templateVm.CreateFromTemplate(optionalRdpTemplate, destination.Id, "Optional RDP", "optional.example.test").RdpOptions == rdpTemplate.RdpOptions, "Optional RDP settings keep template defaults when no override is supplied");
try { LocalTemplateRepository.ValidateAll([template with { RdpOptionsMode = TemplateFieldMode.PromptOptional }]); throw new Exception("Non-RDP template accepted RDP-only prompt behavior"); } catch (InvalidDataException) { }
templateVm.Selected = rdpNode;
templateVm.DuplicateCommand.Execute(null);
Check(templateVm.Selected!.RdpOptions == rdpTemplate.RdpOptions && !templateVm.Selected.InheritRdpOptions, "RDP options and override behavior are preserved when duplicating a connection");
try { templateVm.UpdateSelected("Bad RDP", "RDP", "rdp.example.test", null, "", "", new RdpConnectionOptions("", 20000, 1080, 24)); throw new Exception("Invalid RDP dimensions were accepted"); } catch (ArgumentException) { }
var pinnedTemplate = template with { HostKeyFingerprint = new string('A', 64) };
var otherHost = templateVm.CreateFromTemplate(pinnedTemplate, destination.Id, "Other host", "other.example.test");
Check(otherHost.HostKeyFingerprint == "", "A host-specific SSH pin is not copied to a prompted host");
var fixedPinnedTemplate = template with { Host = "fixed.example.test", HostMode = TemplateFieldMode.Fixed, HostKeyFingerprint = string.Join(":", Enumerable.Repeat("AA", 32)) };
var fixedPinnedNode = templateVm.CreateFromTemplate(fixedPinnedTemplate, destination.Id, "Fixed pinned host");
Check(fixedPinnedNode.Host == "fixed.example.test" && fixedPinnedNode.HostKeyFingerprint == fixedPinnedTemplate.HostKeyFingerprint, "A verified SSH pin is preserved only for its fixed template host");
try { templateVm.CreateFromTemplate(template, Guid.NewGuid(), "Invalid", "host"); throw new Exception("Invalid destination accepted"); } catch (ArgumentException) { }
try { templateVm.CreateFromTemplate(template, destination.Id, "Invalid", ""); throw new Exception("Missing host accepted"); } catch (ArgumentException) { }
templateRepository.Save([]);
Check(new WorkspaceViewModel(Path.Combine(testDir, "template-connections.json")).FindById(created.Id) is not null, "Deleting templates leaves created connections intact across restart");
Check(vm.ConnectionCount == $"{FlattenNodes(vm.AllRoots).Count(node => !node.IsFolder)} connections", "Synthetic connection count matches the current tree");
var pin = new string('A', 64);
Check(SshSession.FingerprintMatches(pin, pin), "Exact SSH host key pin accepted");
Check(SshSession.FingerprintMatches(pin, string.Join(":", Enumerable.Range(0, 32).Select(_ => "aa"))), "Colon separated SSH pin accepted");
Check(!SshSession.FingerprintMatches(pin, new string('B', 64)), "Wrong SSH host key pin rejected");
Check(!SshSession.FingerprintMatches(pin, "SHA256:not-hex"), "Malformed SSH host key pin rejected");
Check(!SshSession.FingerprintMatches(pin, ""), "Empty SSH host key pin rejected");
Check(SshSession.IsValidOptionalHostKeyPin("") && SshSession.IsValidOptionalHostKeyPin(null) && SshSession.IsValidOptionalHostKeyPin(pin) &&
    !SshSession.IsValidOptionalHostKeyPin("not-a-fingerprint"), "SSH host-key pins are optional while malformed explicit pins remain invalid");
var knownHostsPath = Path.Combine(testDir, "ssh", "known_hosts");
var knownHosts = new OpenSshKnownHosts(knownHostsPath);
byte[] firstSshHostKey = RandomNumberGenerator.GetBytes(48);
byte[] changedSshHostKey = RandomNumberGenerator.GetBytes(48);
var declinedKnownHostsPath = Path.Combine(testDir, "ssh", "declined_known_hosts");
Check(new OpenSshKnownHosts(declinedKnownHostsPath).TrustUnknown("declined.example.test", 22, "ssh-ed25519", firstSshHostKey, accepted: false) == SshKnownHostStatus.Unknown &&
    !File.Exists(declinedKnownHostsPath), "Declining SSH first-use trust does not create or write a known_hosts file");
Check(knownHosts.Check("ssh.example.test", 22, "ssh-ed25519", firstSshHostKey) == SshKnownHostStatus.Unknown,
    "An unseen SSH host starts untrusted");
Check(knownHosts.TrustUnknown("ssh.example.test", 22, "ssh-ed25519", firstSshHostKey, accepted: true) == SshKnownHostStatus.Trusted &&
    File.ReadAllText(knownHostsPath).Contains($"ssh.example.test ssh-ed25519 {Convert.ToBase64String(firstSshHostKey)}", StringComparison.Ordinal),
    "Accepting first-use trust appends a standard OpenSSH known_hosts public-key line");
Check(knownHosts.Check("SSH.EXAMPLE.TEST", 22, "ssh-ed25519", firstSshHostKey) == SshKnownHostStatus.Trusted,
    "OpenSSH known_hosts trust is retained and hostname matching is case-insensitive");
Check(knownHosts.Check("ssh.example.test", 22, "ssh-ed25519", changedSshHostKey) == SshKnownHostStatus.Changed &&
    knownHosts.TrustUnknown("ssh.example.test", 22, "ssh-ed25519", changedSshHostKey, accepted: true) == SshKnownHostStatus.Changed,
    "A changed SSH host key is rejected and never silently appended");
var nonDefaultPortKey = RandomNumberGenerator.GetBytes(48);
Check(knownHosts.TrustUnknown("ssh.example.test", 2222, "ssh-ed25519", nonDefaultPortKey, accepted: true) == SshKnownHostStatus.Trusted &&
    knownHosts.Check("ssh.example.test", 2222, "ssh-ed25519", nonDefaultPortKey) == SshKnownHostStatus.Trusted &&
    knownHosts.Check("ssh.example.test", 22, "ssh-ed25519", firstSshHostKey) == SshKnownHostStatus.Trusted,
    "Non-default SSH ports use isolated OpenSSH [host]:port known_hosts identities");
var hashedHostsPath = Path.Combine(testDir, "ssh", "hashed_known_hosts");
var hashedHostKey = RandomNumberGenerator.GetBytes(48);
byte[] hashedHostSalt = RandomNumberGenerator.GetBytes(20);
byte[] hashedHostDigest = HMACSHA1.HashData(hashedHostSalt, Encoding.UTF8.GetBytes("[hashed.example.test]:2200"));
File.WriteAllText(hashedHostsPath,
    $"|1|{Convert.ToBase64String(hashedHostSalt)}|{Convert.ToBase64String(hashedHostDigest)} ssh-ed25519 {Convert.ToBase64String(hashedHostKey)} hashed fixture{Environment.NewLine}");
Check(new OpenSshKnownHosts(hashedHostsPath).Check("hashed.example.test", 2200, "ssh-ed25519", hashedHostKey) == SshKnownHostStatus.Trusted,
    "OpenSSH HMAC-SHA1 hashed hostnames and non-default ports are recognized");
var revokedHostsPath = Path.Combine(testDir, "ssh", "revoked_known_hosts");
var revokedHostKey = RandomNumberGenerator.GetBytes(48);
File.WriteAllText(revokedHostsPath,
    $"@revoked revoked.example.test ssh-ed25519 {Convert.ToBase64String(revokedHostKey)} revoked fixture{Environment.NewLine}");
Check(new OpenSshKnownHosts(revokedHostsPath).Check("revoked.example.test", 22, "ssh-ed25519", revokedHostKey) == SshKnownHostStatus.Revoked &&
    new OpenSshKnownHosts(revokedHostsPath).TrustUnknown("revoked.example.test", 22, "ssh-ed25519", revokedHostKey, accepted: true) == SshKnownHostStatus.Revoked,
    "OpenSSH revoked host keys remain blocked and are never re-added as trusted");
try { await SshSession.ConnectPasswordAsync("127.0.0.1", 22, "test-user", "test-password", "not-a-fingerprint"); throw new Exception("SSH transport accepted a malformed host-key pin"); }
catch (ArgumentException) { }
var integratedConnectionString = SqlSchemaInspector.BuildConnectionString(new SqlServerProfile("sql-test\\instance", "waypoint_test", true));
var workspaceA = new SqlServerProfile("sql-test\\instance", "waypoint_a", true);
var workspaceB = new SqlServerProfile("SQL-TEST\\INSTANCE", "waypoint_b", true);
var staleSqlNode = new ConnectionNode
{
    Name = "Stale record", Protocol = "RDP", Host = "stale.example.test", SqlConstantId = Guid.NewGuid().ToString("B"),
    SqlRowVersion = new byte[8], SqlWorkspaceIdentity = SqlWorkspaceKey.For(workspaceA)
};
var staleSqlFolder = new ConnectionNode
{
    Name = "Stale folder", Protocol = "Folder", SqlConstantId = Guid.NewGuid().ToString("B"),
    SqlRowVersion = new byte[8], SqlWorkspaceIdentity = SqlWorkspaceKey.For(workspaceA)
};
Check(SqlWorkspaceKey.For(workspaceA) == SqlWorkspaceKey.For(workspaceA with { Server = "SQL-TEST\\INSTANCE", Database = "WAYPOINT_A" }),
    "SQL workspace identities normalize server and database names");
bool rejectedCrossWorkspaceUpdate = false;
try { await new SqlConnectionWriter(workspaceB).UpdateAsync(staleSqlNode, "cross-workspace test"); }
catch (InvalidOperationException ex) when (ex.Message.Contains("different SQL workspace", StringComparison.Ordinal)) { rejectedCrossWorkspaceUpdate = true; }
Check(rejectedCrossWorkspaceUpdate, "A same-ID and same-rowversion SQL node from another database is rejected before update opens a connection");
var currentSqlNode = new ConnectionNode
{
    Name = "Current record", Protocol = "RDP", Host = "current.example.test", SqlConstantId = staleSqlNode.SqlConstantId,
    SqlRowVersion = staleSqlNode.SqlRowVersion?.ToArray(), SqlWorkspaceIdentity = SqlWorkspaceKey.For(workspaceB)
};
bool rejectedCrossWorkspaceMoveTarget = false;
try { await new SqlConnectionWriter(workspaceB).MoveAsync(currentSqlNode, staleSqlFolder, 0, "cross-workspace test"); }
catch (InvalidOperationException ex) when (ex.Message.Contains("different SQL workspace", StringComparison.Ordinal)) { rejectedCrossWorkspaceMoveTarget = true; }
Check(rejectedCrossWorkspaceMoveTarget, "A move cannot target a folder node from another SQL database");
bool rejectedCrossWorkspaceDelete = false;
try { await new SqlConnectionWriter(workspaceB).DeleteSubtreeAsync(staleSqlNode, "cross-workspace test"); }
catch (InvalidOperationException ex) when (ex.Message.Contains("different SQL workspace", StringComparison.Ordinal)) { rejectedCrossWorkspaceDelete = true; }
Check(rejectedCrossWorkspaceDelete, "A SQL subtree delete rejects nodes from another database before opening a connection");
bool rejectedCrossWorkspaceCreateParent = false;
try { await new SqlConnectionWriter(workspaceB).CreateAsync(new ConnectionNode { Name = "New item", Protocol = "RDP", Host = "new.example.test" }, staleSqlFolder, "cross-workspace test"); }
catch (InvalidOperationException ex) when (ex.Message.Contains("different SQL workspace", StringComparison.Ordinal)) { rejectedCrossWorkspaceCreateParent = true; }
Check(rejectedCrossWorkspaceCreateParent, "A SQL create cannot attach a record to a folder from another database");
var staleSqlArchive = new SqlArchiveBatch(Guid.NewGuid(), DateTime.UtcNow, "DELETE", 1)
{ SqlWorkspaceIdentity = SqlWorkspaceKey.For(workspaceA) };
bool rejectedCrossWorkspaceArchiveRestore = false;
try { await new SqlConnectionWriter(workspaceB).RestoreAsync(staleSqlArchive, "cross-workspace test"); }
catch (InvalidOperationException ex) when (ex.Message.Contains("different SQL workspace", StringComparison.Ordinal)) { rejectedCrossWorkspaceArchiveRestore = true; }
Check(rejectedCrossWorkspaceArchiveRestore, "A SQL archive batch from another database cannot be restored in the active workspace");
var connectionListKeyProfile = new SqlServerProfile("sql-test\\instance", "waypoint_test", false, "waypoint_reader");
var connectionListKeyTarget = WindowsCredentialStore.GetSqlConnectionListPasswordTarget(connectionListKeyProfile);
Check(connectionListKeyTarget.StartsWith("WayPoint.SqlWorkspace.MasterKey.", StringComparison.Ordinal) &&
    connectionListKeyTarget == WindowsCredentialStore.GetSqlConnectionListPasswordTarget(new SqlServerProfile("SQL-TEST\\INSTANCE", "waypoint_test", false, "waypoint_reader")),
    "Remembered connection-list keys normalize the server name and preserve database/login identity");
Check(connectionListKeyTarget != WindowsCredentialStore.GetSqlConnectionListPasswordTarget(connectionListKeyProfile with { Database = "other_database" }) &&
    connectionListKeyTarget != WindowsCredentialStore.GetSqlConnectionListPasswordTarget(connectionListKeyProfile with { Database = "WAYPOINT_TEST" }) &&
    connectionListKeyTarget != WindowsCredentialStore.GetSqlConnectionListPasswordTarget(connectionListKeyProfile with { Username = "other_user" }) &&
    connectionListKeyTarget != WindowsCredentialStore.GetSqlConnectionListPasswordTarget(connectionListKeyProfile with { UseWindowsAuthentication = true }),
    "Remembered connection-list keys are isolated by database, login mode and SQL username");
try { WindowsCredentialStore.SaveSqlConnectionListPassword(connectionListKeyProfile, MRemoteNgSqlCredentialCrypto.DefaultRootKey); throw new Exception("Credential Manager accepted the public mRemoteNG default key for storage"); }
catch (ArgumentException) { }
var integratedBuilder = new SqlConnectionStringBuilder(integratedConnectionString);
Check(integratedBuilder.IntegratedSecurity && integratedBuilder.Encrypt && !integratedBuilder.TrustServerCertificate, "SQL discovery requires Windows auth with encrypted, validated TLS");
Check(integratedBuilder.ConnectTimeout <= 8 && !integratedBuilder.Pooling && integratedBuilder.ApplicationIntent == ApplicationIntent.ReadWrite, "SQL discovery and writable operations use bounded, non-pooled connections routed to the writable primary");
var sqlPassword = "ephemeral-password";
var sqlAuthenticationProfile = new SqlServerProfile("localhost", "waypoint_test", false, "waypoint_reader");
var windowsAuthenticationProfile = new SqlServerProfile("localhost", "waypoint_test", true);
var sqlBuilder = new SqlConnectionStringBuilder(SqlSchemaInspector.BuildConnectionString(sqlAuthenticationProfile, sqlPassword));
Check(sqlBuilder.UserID == "waypoint_reader" && sqlBuilder.Password == sqlPassword && sqlBuilder.Encrypt && !sqlBuilder.TrustServerCertificate, "SQL auth password is accepted only as an explicit session input with TLS validation");
try { SqlSchemaInspector.BuildConnectionString(new SqlServerProfile("localhost", "waypoint_test", false, "waypoint_reader")); throw new Exception("SQL auth accepted a missing session password"); } catch (ArgumentException) { }
Check(WindowsCredentialStore.GetSqlWorkspaceCredentialAction(windowsAuthenticationProfile, rememberPassword: false, sessionPassword: null) == SqlWorkspaceCredentialAction.PreserveExisting &&
      WindowsCredentialStore.GetSqlWorkspaceCredentialAction(windowsAuthenticationProfile, rememberPassword: true, sessionPassword: "unused") == SqlWorkspaceCredentialAction.PreserveExisting,
    "Windows-authenticated SQL workspaces preserve any existing password-vault entry and never delete it due to the remember toggle");
Check(WindowsCredentialStore.GetSqlWorkspaceCredentialAction(sqlAuthenticationProfile, rememberPassword: true, sessionPassword: sqlPassword) == SqlWorkspaceCredentialAction.Save &&
      WindowsCredentialStore.GetSqlWorkspaceCredentialAction(sqlAuthenticationProfile, rememberPassword: false, sessionPassword: sqlPassword) == SqlWorkspaceCredentialAction.Delete,
    "SQL-authenticated credential policy saves only when explicitly remembered and deletes when remembering is disabled");
using (var canceledSqlOperation = new CancellationTokenSource())
{
    canceledSqlOperation.Cancel();
    try
    {
        await new SqlSchemaInspector().TestConnectionAsync(new SqlServerProfile("127.0.0.1", "canceled_test", true), cancellationToken: canceledSqlOperation.Token);
        throw new Exception("A pre-canceled SQL operation unexpectedly connected");
    }
    catch (OperationCanceledException) { }
}
Check(true, "SQL connection operations honor cancellation before opening a network connection");
var mremotengSchema = new Dictionary<string, SqlTableSchema>(StringComparer.OrdinalIgnoreCase)
{
    ["dbo.tblCons"] = new("dbo", "tblCons", ["ID", "ConstantID", "ParentID", "PositionID", "LastChange", "Name", "Type", "Hostname", "Protocol", "Port", "Username", "Password", "RDGatewayPassword"],
        [new("ID", "int", 4, 10, 0, false, true, null), new("ConstantID", "varchar", 128, 0, 0, false, false, null), new("Port", "int", 4, 10, 0, false, false, null)]),
    ["dbo.tblRoot"] = new("dbo", "tblRoot", ["Name", "Export", "Protected", "ConfVersion"]),
    ["dbo.tblUpdate"] = new("dbo", "tblUpdate", ["LastUpdate"])
};
var report = SqlSchemaInspector.CreateReport("test", "isolated", mremotengSchema);
Check(report.LooksLikeMRemoteNg && report.Fingerprint.Length == 64, "Schema discovery recognizes required mRemoteNG columns in all three tables");
var rowCountSchema = new Dictionary<string, SqlTableSchema>(mremotengSchema, StringComparer.OrdinalIgnoreCase)
{
    ["dbo.tblCons"] = mremotengSchema["dbo.tblCons"] with { ApproximateRowCount = 457 }
};
Check(SqlSchemaInspector.CreateReport("test", "isolated", rowCountSchema).LooksLikeMRemoteNg && rowCountSchema["dbo.tblCons"].ApproximateRowCount == 457, "SQL table metadata can report approximate row counts without loading connection data");
var changedTypeSchema = new Dictionary<string, SqlTableSchema>(mremotengSchema, StringComparer.OrdinalIgnoreCase)
{
    ["dbo.tblCons"] = mremotengSchema["dbo.tblCons"] with { ColumnDetails = [new("ID", "int", 4, 10, 0, false, true, null), new("ConstantID", "nvarchar", 256, 0, 0, false, false, null), new("Port", "int", 4, 10, 0, false, false, null)] }
};
Check(SqlSchemaInspector.CreateReport("test", "isolated", changedTypeSchema).Fingerprint != report.Fingerprint, "Schema fingerprint includes SQL types, lengths, nullability, identity and default metadata");
Check(!SqlSchemaInspector.CreateReport("test", "isolated", new Dictionary<string, SqlTableSchema>()).LooksLikeMRemoteNg, "Schema discovery rejects incomplete layouts");
var ambiguousSchema = new Dictionary<string, SqlTableSchema>(mremotengSchema, StringComparer.OrdinalIgnoreCase) { ["legacy.tblCons"] = new("legacy", "tblCons", ["ConstantID"]) };
Check(!SqlSchemaInspector.CreateReport("test", "isolated", ambiguousSchema).LooksLikeMRemoteNg, "Schema discovery does not certify ambiguous duplicate table names");
var safeSelect = SqlConnectionReader.BuildSelectCommand(mremotengSchema["dbo.tblCons"].Columns);
Check(safeSelect.Contains("[ConstantID]", StringComparison.Ordinal) && !safeSelect.Contains("[Password]", StringComparison.Ordinal) && !safeSelect.Contains("[RDGatewayPassword]", StringComparison.Ordinal), "SQL row reads use a fixed projection that excludes password columns");
var authenticatedCredentialSelect = SqlConnectionReader.BuildSelectCommand(mremotengSchema["dbo.tblCons"].Columns, includeEncryptedPasswords: true);
Check(authenticatedCredentialSelect.Contains("[Password]", StringComparison.Ordinal) && authenticatedCredentialSelect.Contains("[RDGatewayPassword]", StringComparison.Ordinal), "Encrypted SQL credentials are included only in the explicit authenticated read projection");
var boundedSqlData = new DataTable("bounded SQL read");
boundedSqlData.Columns.Add("WayPointOptions", typeof(string));
boundedSqlData.Rows.Add(new string('x', 32_768));
using (var boundedReader = new BoundedDataTableReader(boundedSqlData))
    Check((await SqlConnectionReader.ReadBoundedRowsAsync(boundedReader)).Rows.Count == 1, "SQL streaming reader accepts option data at its supported size limit");
var oversizedSqlData = new DataTable("oversized SQL read");
oversizedSqlData.Columns.Add("WayPointOptions", typeof(string));
oversizedSqlData.Rows.Add(new string('x', 32_769));
var oversizedReader = new BoundedDataTableReader(oversizedSqlData);
try
{
    using (oversizedReader)
    await SqlConnectionReader.ReadBoundedRowsAsync(oversizedReader);
    throw new Exception("The SQL streaming reader accepted an oversized settings payload");
}
catch (InvalidDataException ex) when (ex.Message.Contains("supported text size", StringComparison.Ordinal))
{
    Check(oversizedReader.StringBufferReadCount == 0 && oversizedReader.GetStringCallCount == 0,
        "SQL rejects an over-limit string after reading only its length, before allocating its contents");
}
var unsupportedReader = new BoundedDataTableReader(boundedSqlData, supportsCharacterStreaming: false);
try
{
    using (unsupportedReader)
        await SqlConnectionReader.ReadBoundedRowsAsync(unsupportedReader);
    throw new Exception("The SQL streaming reader accepted a provider that cannot inspect string lengths safely");
}
catch (InvalidDataException ex) when (ex.Message.Contains("cannot be inspected without materializing", StringComparison.Ordinal))
{
    Check(unsupportedReader.GetStringCallCount == 0, "Unsupported SQL readers fail without using an unbounded GetString fallback");
}
var oversizedRowSet = new DataTable("oversized row set");
oversizedRowSet.Columns.Add("Name", typeof(string));
for (int row = 0; row < SqlConnectionReader.MaximumConnectionCount; row++) oversizedRowSet.Rows.Add("x");
using (var maximumRowsReader = new BoundedDataTableReader(oversizedRowSet))
    Check((await SqlConnectionReader.ReadBoundedRowsAsync(maximumRowsReader)).Rows.Count == SqlConnectionReader.MaximumConnectionCount,
        "SQL streaming reader accepts exactly the supported 50,000-row limit");
oversizedRowSet.Rows.Add("x");
try
{
    using var oversizedRowsReader = new BoundedDataTableReader(oversizedRowSet);
    await SqlConnectionReader.ReadBoundedRowsAsync(oversizedRowsReader);
    throw new Exception("The SQL streaming reader accepted more than its row limit");
}
catch (InvalidDataException ex) when (ex.Message.Contains("safe item limit", StringComparison.Ordinal)) { }
var rowData = new DataTable("tblCons");
foreach (var column in new (string Name, Type Type)[] { ("ConstantID", typeof(string)), ("ParentID", typeof(string)), ("PositionID", typeof(int)), ("Name", typeof(string)), ("Type", typeof(string)), ("Hostname", typeof(string)), ("Protocol", typeof(string)), ("Port", typeof(int)), ("Username", typeof(string)), ("Description", typeof(string)), ("Expanded", typeof(bool)), ("DomainName", typeof(string)), ("Colors", typeof(string)), ("Resolution", typeof(string)), ("RedirectDiskDrives", typeof(bool)), ("RedirectPrinters", typeof(bool)), ("RedirectClipboard", typeof(bool)), ("RedirectSound", typeof(string)), ("RedirectAudioCapture", typeof(bool)), ("UseCredSsp", typeof(bool)), ("RDGatewayUsageMethod", typeof(string)), ("RDGatewayHostname", typeof(string)), ("RDGatewayUseConnectionCredentials", typeof(string)), ("InheritPort", typeof(bool)), ("InheritUsername", typeof(bool)), ("InheritResolution", typeof(bool)) }) rowData.Columns.Add(column.Name, column.Type);
var sqlFolderId = Guid.NewGuid(); var sqlRdpId = Guid.NewGuid(); var sqlSshId = Guid.NewGuid();
rowData.Rows.Add(sqlFolderId.ToString(), "", 0, "Operations", "Container", "", "RDP", 2222, "ops-user", "", true, "LAB", "Colors16Bit", "FitToWindow", true, true, true, "DoNotPlay", false, true, "Always", "gateway.test", "Yes", false, false, false);
rowData.Rows.Add(sqlRdpId.ToString(), sqlFolderId.ToString(), 20, "App server", "Connection", "app.test", "RDP", 3389, "ops-user", "Production app", false, "", "Colors32Bit", "Res1600x900", false, false, false, "BringToThisComputer", false, true, "Never", "", "Yes", true, true, false);
rowData.Rows.Add(sqlSshId.ToString(), "", 10, "Gateway", "Connection", "ssh.test", "SSH2", 22, "ops-user", "", false, "", "Colors32Bit", "", false, false, false, "DoNotPlay", false, true, "Never", "", "Yes", false, false, false);
DataTable BuildPortMappingFixture(params (string Type, int? Port, bool InheritPort)[] entries)
{
    var fixture = rowData.Clone();
    for (int index = 0; index < entries.Length; index++)
    {
        var (type, port, inheritPort) = entries[index];
        object[] values = (object[])(type == "Container" ? rowData.Rows[0].ItemArray : rowData.Rows[1].ItemArray).Clone();
        values[0] = Guid.NewGuid().ToString("B");
        values[1] = "";
        values[2] = index;
        values[3] = $"{type} port case {index}";
        values[4] = type;
        values[5] = type == "Container" ? "" : "port.example.test";
        values[7] = port.HasValue ? port.Value : DBNull.Value;
        values[23] = inheritPort;
        fixture.Rows.Add(values);
    }
    return fixture;
}
DataTable BuildNumericPortMappingFixture(Type portType, object port, string rowType = "Connection", bool inheritPort = false)
{
    var fixture = rowData.Clone();
    int portOrdinal = fixture.Columns["Port"]!.Ordinal;
    fixture.Columns.Remove("Port");
    var numericPort = fixture.Columns.Add("Port", portType);
    numericPort.SetOrdinal(portOrdinal);
    DataRow template = rowType == "Container" ? rowData.Rows[0] : rowData.Rows[1];
    DataRow row = fixture.NewRow();
    foreach (DataColumn column in fixture.Columns)
        row[column] = column.ColumnName.Equals("Port", StringComparison.OrdinalIgnoreCase) ? port : template[column.ColumnName];
    row["ConstantID"] = Guid.NewGuid().ToString("B");
    row["ParentID"] = "";
    row["PositionID"] = 0;
    row["Name"] = $"{rowType} numeric port case";
    row["Type"] = rowType;
    row["Hostname"] = rowType == "Container" ? "" : "numeric-port.example.test";
    row["InheritPort"] = inheritPort;
    fixture.Rows.Add(row);
    return fixture;
}
var nullablePortTree = SqlConnectionReader.MapRows(BuildPortMappingFixture(
    ("Connection", null, false), ("Connection", 0, false), ("Connection", 3391, false), ("Connection", 3393, true),
    ("Container", null, false), ("Container", 0, false), ("Container", 3392, false), ("Container", 3394, true)));
Check(nullablePortTree.Roots.Single(node => node.Name == "Connection port case 0").Port is null &&
      nullablePortTree.Roots.Single(node => node.Name == "Connection port case 1").Port is null &&
      nullablePortTree.Roots.Single(node => node.Name == "Connection port case 2").Port == 3391 &&
      nullablePortTree.Roots.Single(node => node.Name == "Connection port case 3") is { Port: null, InheritPort: true } &&
      nullablePortTree.Roots.Single(node => node.Name == "Container port case 4").DefaultPort is null &&
      nullablePortTree.Roots.Single(node => node.Name == "Container port case 5").DefaultPort is null &&
      nullablePortTree.Roots.Single(node => node.Name == "Container port case 6").DefaultPort == 3392 &&
      nullablePortTree.Roots.Single(node => node.Name == "Container port case 7") is { DefaultPort: 3394, InheritPort: true },
    "SQL row mapping retains null/zero as inherited defaults, preserves valid explicit ports, and honors valid inheritance flags");
foreach (string rowType in new[] { "Connection", "Container" })
foreach (int invalidPort in new[] { -1, 65536 })
{
    try
    {
        SqlConnectionReader.MapRows(BuildPortMappingFixture((rowType, invalidPort, true)));
        throw new Exception($"SQL row mapping accepted invalid inherited {rowType} port {invalidPort}");
    }
    catch (InvalidDataException ex) when (ex.Message.Contains("port", StringComparison.OrdinalIgnoreCase)) { }
}
Check(true, "SQL row mapping rejects negative and over-range nonzero ports on both connection and folder rows, including inherited connections");
var integralDecimalPortTree = SqlConnectionReader.MapRows(BuildNumericPortMappingFixture(typeof(decimal), 3390.0m));
Check(integralDecimalPortTree.Roots.Single().Port == 3390,
    "SQL row mapping accepts integral decimal port values without changing the port");
foreach ((Type Type, object Value) fractionalPort in new[]
{
    (typeof(decimal), (object)3390.5m),
    (typeof(double), 3389.5d),
    (typeof(decimal), 0.5m)
})
{
    try
    {
        SqlConnectionReader.MapRows(BuildNumericPortMappingFixture(fractionalPort.Type, fractionalPort.Value, inheritPort: true));
        throw new Exception($"SQL row mapping rounded fractional {fractionalPort.Type.Name} port {fractionalPort.Value} instead of rejecting it");
    }
    catch (InvalidDataException ex) when (ex.Message.Contains("port", StringComparison.OrdinalIgnoreCase)) { }
}
Check(true, "SQL row mapping rejects fractional decimal and double ports instead of rounding them, even when inherited");
var sqlTree = SqlConnectionReader.MapRows(rowData);
Check(sqlTree.ConnectionCount == 3 && sqlTree.UnresolvedParentCount == 0 && sqlTree.Roots.Select(node => node.Name).SequenceEqual(["Operations", "Gateway"]), "SQL row mapping retains connection hierarchy and sibling order");
foreach (int rowCount in new[] { 5_000, SqlConnectionReader.MaximumConnectionCount })
{
    var fixture = rowData.Clone();
    object[] prototype = (object[])rowData.Rows[1].ItemArray.Clone();
    for (int index = 0; index < rowCount; index++)
    {
        var values = (object[])prototype.Clone();
        values[0] = Guid.NewGuid().ToString("B"); values[1] = ""; values[2] = index;
        values[3] = $"Performance host {index:D5}"; values[5] = $"host-{index:D5}.example.test";
        fixture.Rows.Add(values);
    }
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    long beforeBytes = GC.GetTotalMemory(forceFullCollection: true);
    var readTimer = Stopwatch.StartNew();
    using var fixtureReader = new BoundedDataTableReader(fixture);
    var boundedFixture = await SqlConnectionReader.ReadBoundedRowsAsync(fixtureReader);
    readTimer.Stop();
    var mapTimer = Stopwatch.StartNew();
    var mappedFixture = SqlConnectionReader.MapRows(boundedFixture);
    mapTimer.Stop();
    long retainedBytes = GC.GetTotalMemory(forceFullCollection: false) - beforeBytes;
    Check(mappedFixture.ConnectionCount == rowCount, $"SQL tree materialization and mapping accept {rowCount:N0} realistic flat connection rows");
    Console.WriteLine($"Synthetic SQL read/map: {rowCount:N0} rows; materialize {readTimer.Elapsed.TotalMilliseconds:F0} ms, map {mapTimer.Elapsed.TotalMilliseconds:F0} ms; approximate retained managed heap {Math.Max(0, retainedBytes) / 1_048_576d:F1} MiB.");
    fixture.Dispose();
    GC.KeepAlive(mappedFixture);
}
DataTable BuildDepthFixture(int depth)
{
    var fixture = rowData.Clone();
    var ids = Enumerable.Range(0, depth).Select(_ => Guid.NewGuid()).ToArray();
    for (int level = 0; level < depth; level++)
    {
        var values = (object[])rowData.Rows[0].ItemArray.Clone();
        values[0] = ids[level].ToString("B");
        values[1] = level == 0 ? "" : ids[level - 1].ToString("B");
        values[2] = level;
        values[3] = $"Depth {level + 1}";
        values[4] = "Container";
        fixture.Rows.Add(values);
    }
    return fixture;
}
Check(SqlConnectionReader.MapRows(BuildDepthFixture(SqlConnectionReader.MaximumHierarchyDepth)).ConnectionCount == SqlConnectionReader.MaximumHierarchyDepth,
    "SQL row mapping accepts a tree at the exact 256-level supported depth");
try
{
    SqlConnectionReader.MapRows(BuildDepthFixture(SqlConnectionReader.MaximumHierarchyDepth + 1));
    throw new Exception("The SQL tree mapper accepted a hierarchy deeper than its supported limit");
}
catch (InvalidDataException ex) when (ex.Message.Contains("depth limit", StringComparison.Ordinal)) { }
Check(sqlTree.Roots.Single(node => node.Name == "Operations").Children.Single().Port is null && sqlTree.Roots.Single(node => node.Name == "Operations").Children.Single().InheritUsername && sqlTree.Roots.Single(node => node.Name == "Gateway").Protocol == "SSH2", "SQL row mapping preserves folder inheritance and mRemoteNG protocol labels");
Check(sqlTree.Roots.Single(node => node.Name == "Operations").Children.Single().RdpOptions is { DesktopWidth: 1600, DesktopHeight: 900 }, "SQL mRemoteNG row mapping retains fixed RDP resolution");
var splitAudioSqlRows = new DataTable("split audio inheritance tblCons");
foreach (var column in new (string Name, Type Type)[]
{
    ("ConstantID", typeof(string)), ("ParentID", typeof(string)), ("PositionID", typeof(int)),
    ("Name", typeof(string)), ("Type", typeof(string)), ("Hostname", typeof(string)), ("Protocol", typeof(string)),
    ("Port", typeof(int)), ("Username", typeof(string)), ("RedirectSound", typeof(string)),
    ("RedirectAudioCapture", typeof(bool)), ("InheritRedirectSound", typeof(bool)), ("InheritRedirectAudioCapture", typeof(bool))
}) splitAudioSqlRows.Columns.Add(column.Name, column.Type);
var splitAudioFolderId = Guid.NewGuid();
var inheritOutputOnlyId = Guid.NewGuid();
var inheritMicrophoneOnlyId = Guid.NewGuid();
splitAudioSqlRows.Rows.Add(splitAudioFolderId.ToString("B"), "", 0, "Audio defaults", "Container", "", "RDP", 3389, "", "LeaveAtRemote", true, false, false);
splitAudioSqlRows.Rows.Add(inheritOutputOnlyId.ToString("B"), splitAudioFolderId.ToString("B"), 1, "Inherit output", "Connection", "rdp1.test", "RDP", 3389, "", "DoNotPlay", false, true, false);
splitAudioSqlRows.Rows.Add(inheritMicrophoneOnlyId.ToString("B"), splitAudioFolderId.ToString("B"), 2, "Inherit microphone", "Connection", "rdp2.test", "RDP", 3389, "", "DoNotPlay", false, false, true);
var splitAudioSqlTree = SqlConnectionReader.MapRows(splitAudioSqlRows);
var splitOutputNode = splitAudioSqlTree.Roots.Single().Children.Single(node => node.Id == inheritOutputOnlyId);
var splitMicrophoneNode = splitAudioSqlTree.Roots.Single().Children.Single(node => node.Id == inheritMicrophoneOnlyId);
Check(splitOutputNode.InheritRdpAudioOutput && !splitOutputNode.InheritRdpMicrophone &&
      !splitMicrophoneNode.InheritRdpAudioOutput && splitMicrophoneNode.InheritRdpMicrophone,
    "SQL row mapping preserves mixed audio-output and microphone inheritance flags independently");
var splitAudioSqlView = new WorkspaceViewModel(Path.Combine(testDir, "split-audio-sql.json"));
splitAudioSqlView.ShowSqlReadOnlyWorkspace(splitAudioSqlTree.Roots, "split audio fixture", "split-audio-fixture");
Check(splitAudioSqlView.GetEffectiveRdpOptions(inheritOutputOnlyId) is { AudioRedirection: RdpAudioRedirection.PlayOnRemote, RedirectMicrophone: false } &&
      splitAudioSqlView.GetEffectiveRdpOptions(inheritMicrophoneOnlyId) is { AudioRedirection: RdpAudioRedirection.Disabled, RedirectMicrophone: true },
    "SQL effective RDP options resolve audio output and microphone capture from their independent inheritance columns");
var smartSizeSqlRows = rowData.Clone();
var smartSizeSqlValues = (object[])rowData.Rows[1].ItemArray.Clone();
smartSizeSqlValues[13] = "SmartSize";
smartSizeSqlRows.Rows.Add(smartSizeSqlValues);
Check(SqlConnectionReader.MapRows(smartSizeSqlRows).Roots.Single().RdpOptions.SmartSizing, "SQL mRemoteNG mapping preserves SmartSize scaling behavior");
var vncCredentialRows = new DataTable("tblCons");
foreach (var column in new (string Name, Type Type)[] { ("ConstantID", typeof(string)), ("ParentID", typeof(string)), ("PositionID", typeof(int)), ("Name", typeof(string)), ("Type", typeof(string)), ("Hostname", typeof(string)), ("Protocol", typeof(string)), ("Port", typeof(int)), ("Username", typeof(string)), ("Password", typeof(string)) }) vncCredentialRows.Columns.Add(column.Name, column.Type);
const string sqlVncPassword = "fixture-vnc-password";
vncCredentialRows.Rows.Add(Guid.NewGuid().ToString(), "", 1, "VNC fixture", "Connection", "vnc.test", "VNC", 5900, "", EncryptMRemoteNgFixture(sqlVncPassword, MRemoteNgSqlCredentialCrypto.DefaultRootKey));
var sqlVncCredentials = SqlConnectionReader.MapRows(vncCredentialRows, MRemoteNgSqlCredentialCrypto.DefaultRootKey);
var sqlVncCredential = sqlVncCredentials.Roots.Single();
Check(sqlVncCredentials.Credentials[sqlVncCredential.Id].Password == sqlVncPassword,
    "SQL-mapped VNC credentials decrypt into the separate runtime credential result, not the connection profile");
var inheritedSqlCredentialRows = new DataTable("tblCons");
foreach (var column in new (string Name, Type Type)[]
{
    ("ConstantID", typeof(string)), ("ParentID", typeof(string)), ("PositionID", typeof(int)), ("Name", typeof(string)),
    ("Type", typeof(string)), ("Hostname", typeof(string)), ("Protocol", typeof(string)), ("Port", typeof(int)),
    ("Username", typeof(string)), ("Password", typeof(string)), ("RDGatewayPassword", typeof(string)),
    ("InheritPassword", typeof(bool)), ("InheritRDGatewayPassword", typeof(bool))
}) inheritedSqlCredentialRows.Columns.Add(column.Name, column.Type);
var inheritedCredentialFolderId = Guid.NewGuid();
var inheritedCredentialConnectionId = Guid.NewGuid();
string inheritedFixturePassword = "folder-credential-fixture";
string inheritedFixtureGatewayPassword = "folder-gateway-fixture";
inheritedSqlCredentialRows.Rows.Add(inheritedCredentialFolderId.ToString("B"), "", 1, "Credential folder", "Container", "", "RDP", 3389, "",
    EncryptMRemoteNgFixture(inheritedFixturePassword, MRemoteNgSqlCredentialCrypto.DefaultRootKey),
    EncryptMRemoteNgFixture(inheritedFixtureGatewayPassword, MRemoteNgSqlCredentialCrypto.DefaultRootKey), false, false);
inheritedSqlCredentialRows.Rows.Add(inheritedCredentialConnectionId.ToString("B"), inheritedCredentialFolderId.ToString("B"), 1, "Inherited SSH", "Connection", "ssh.test", "SSH2", 22, "",
    "", "", true, true);
var inheritedSqlCredentialTree = SqlConnectionReader.MapRows(inheritedSqlCredentialRows, MRemoteNgSqlCredentialCrypto.DefaultRootKey);
var inheritedCredentialFolder = inheritedSqlCredentialTree.Roots.Single();
var inheritedCredentialNode = inheritedCredentialFolder.Children.Single();
Check(inheritedCredentialNode.SqlHasEffectivePassword && inheritedCredentialNode.SqlHasEffectiveGatewayPassword &&
    inheritedSqlCredentialTree.Credentials[inheritedCredentialNode.Id] is { Password: var inheritedPassword, GatewayPassword: var inheritedGatewayPassword } &&
    inheritedPassword == inheritedFixturePassword && inheritedGatewayPassword == inheritedFixtureGatewayPassword,
    "SQL-inherited credentials resolve to the separate runtime credential map while profile nodes retain only credential-state flags");
var authenticatedSqlCredentialRows = vncCredentialRows.Clone();
authenticatedSqlCredentialRows.Rows.Clear();
authenticatedSqlCredentialRows.Columns.Add("RDGatewayPassword", typeof(string));
authenticatedSqlCredentialRows.Columns.Add("RDPAuthenticationLevel", typeof(string));
string authenticatedGatewayCredential = privateCrypto.Encrypt("gateway-fixture", "RDGatewayPassword");
authenticatedSqlCredentialRows.Rows.Add(boundCredentialId.ToString("B"), "", 1, "Authenticated SQL fixture", "Connection", "rdp.test", "RDP", 3389, "waypoint",
    privateCredential, authenticatedGatewayCredential, "Warn");
var authenticatedSqlCredentials = SqlConnectionReader.MapRows(authenticatedSqlCredentialRows, privateRootKey);
var authenticatedSqlCredential = authenticatedSqlCredentials.Roots.Single();
Check(authenticatedSqlCredentials.Credentials[authenticatedSqlCredential.Id] is { Password: var mappedPassword, GatewayPassword: "gateway-fixture" } && mappedPassword == cryptoProbe,
    "SQL row mapping reads purpose-bound credentials into the separate runtime credential result alongside legacy mRemoteNG credentials");
var publicDefaultSqlRows = authenticatedSqlCredentialRows.Clone();
publicDefaultSqlRows.Rows.Clear();
Guid publicDefaultMappedId = Guid.NewGuid();
string publicDefaultMappedCipher = publicDefaultCrypto.EncryptForConnection(cryptoProbe, publicDefaultMappedId, "Password");
publicDefaultSqlRows.Rows.Add(publicDefaultMappedId.ToString("B"), "", 1, "Public-default-key SQL fixture", "Connection", "ssh-default.test", "SSH", 22, "waypoint",
    publicDefaultMappedCipher, "", "Warn");
var mappedPublicDefaultSql = SqlConnectionReader.MapDatabaseRows(publicDefaultSqlRows, MRemoteNgSqlCredentialCrypto.DefaultRootKey);
Check(mappedPublicDefaultSql.Credentials[publicDefaultMappedId] is { Password: var mappedDefaultPassword } && mappedDefaultPassword == cryptoProbe,
    "SQL row mapping decrypts WayPoint credential envelopes while preserving the existing public default key");
var rowBoundSqlRows = authenticatedSqlCredentialRows.Clone();
Guid rowBoundSqlId = Guid.NewGuid();
string rowBoundSqlPassword = privateCrypto.EncryptForConnection("row-bound-fixture", rowBoundSqlId, "Password");
string rowBoundSqlGateway = privateCrypto.EncryptForConnection("row-bound-gateway-fixture", rowBoundSqlId, "RDGatewayPassword");
rowBoundSqlRows.Rows.Add(rowBoundSqlId.ToString("B"), "", 2, "Row-bound SQL fixture", "Connection", "rdp-bound.test", "RDP", 3389, "waypoint",
    rowBoundSqlPassword, rowBoundSqlGateway, "Warn");
var mappedRowBoundSql = SqlConnectionReader.MapDatabaseRows(rowBoundSqlRows, privateRootKey);
Check(mappedRowBoundSql.Credentials[rowBoundSqlId] is { Password: "row-bound-fixture", GatewayPassword: "row-bound-gateway-fixture" },
    "SQL row mapping decrypts new credentials using the row identifier and matching credential purpose");
var relocatedRowCredentialRows = authenticatedSqlCredentialRows.Clone();
var relocatedRowId = Guid.NewGuid();
relocatedRowCredentialRows.Rows.Add(relocatedRowId.ToString("B"), "", 1, "Relocated row-bound credential", "Connection", "rdp.test", "RDP", 3389, "waypoint",
    rowBoundSqlPassword, "", "Warn");
try
{
    SqlConnectionReader.MapDatabaseRows(relocatedRowCredentialRows, privateRootKey);
    throw new Exception("SQL row mapping accepted an intact row-bound envelope moved to another connection");
}
catch (InvalidDataException ex) when (ex.InnerException is System.Security.Cryptography.CryptographicException)
{
    Check(true, "Moving an intact SQL credential envelope to another row is rejected during read");
}
var relocatedPurposeRows = authenticatedSqlCredentialRows.Clone();
relocatedPurposeRows.Rows.Add(Guid.NewGuid().ToString("B"), "", 1, "Relocated purpose credential", "Connection", "rdp.test", "RDP", 3389, "waypoint",
    rowBoundSqlGateway, "", "Warn");
try
{
    SqlConnectionReader.MapDatabaseRows(relocatedPurposeRows, privateRootKey);
    throw new Exception("SQL row mapping accepted an intact credential moved to another field purpose");
}
catch (InvalidDataException ex) when (ex.InnerException is System.Security.Cryptography.CryptographicException)
{
    Check(true, "Moving an intact SQL credential envelope to another purpose is rejected during read");
}
var corruptedAuthenticatedSqlRows = authenticatedSqlCredentialRows.Clone();
corruptedAuthenticatedSqlRows.Rows.Add(Guid.NewGuid().ToString("B"), "", 1, "Corrupted SQL credential", "Connection", "rdp.test", "RDP", 3389, "waypoint",
    authenticatedGatewayCredential, authenticatedGatewayCredential, "Warn");
try
{
    SqlConnectionReader.MapDatabaseRows(corruptedAuthenticatedSqlRows, privateRootKey);
    throw new Exception("SQL database mapping accepted a credential encrypted for another field");
}
catch (InvalidDataException ex) when (ex.InnerException is System.Security.Cryptography.CryptographicException)
{
    Check(true, "Corrupt or purpose-mismatched SQL credential envelopes become recoverable invalid-data errors");
}
Check(authenticatedSqlCredential.RdpOptions.ServerAuthenticationLevel == RdpServerAuthenticationLevel.Warn &&
    RdpOptionChoices.ParseMRemoteServerAuthentication("NoAuth") == RdpServerAuthenticationLevel.Require &&
    RdpOptionChoices.ParseMRemoteServerAuthentication("Strict") == RdpServerAuthenticationLevel.Require,
    "SQL RDP mapping preserves Warn and normalizes the legacy NoAuth policy to required server authentication");
var credentialNode = new ConnectionNode { Protocol = "SSH", Host = " Example.Test ", Port = 22 };
var credentialAlias = new ConnectionNode { Id = credentialNode.Id, Protocol = "SSH", Host = "example.test" };
Check(WindowsCredentialStore.GetTarget(credentialNode) == WindowsCredentialStore.GetTarget(credentialAlias), "Credential Manager targets are stable for normalized host identity");
Check(WindowsCredentialStore.GetTarget(credentialNode).StartsWith("WayPoint.Connection.", StringComparison.Ordinal), "New credential targets use the WayPoint product identity");
Check(WindowsCredentialStore.GetTarget(credentialNode) != WindowsCredentialStore.GetTarget(new ConnectionNode { Id = credentialNode.Id, Protocol = "SSH", Host = "other.example.test", Port = 22 }), "Saved credential targets are bound to the connection host");
var gatewayProfile = new RdpConnectionOptions { GatewayHost = "Gateway.Example.Test", GatewayUsername = "ops", GatewayDomain = "EXAMPLE", GatewayUsage = RdpGatewayUsageMethod.Always, UseConnectionCredentials = false };
var normalizedGatewayProfile = gatewayProfile with { GatewayHost = " gateway.example.test ", GatewayUsername = "OPS", GatewayDomain = "example" };
var changedGatewayProfile = gatewayProfile with { GatewayHost = "other-gateway.example.test" };
var changedGatewayAccount = gatewayProfile with { GatewayUsername = "different-user" };
var gatewayTarget = WindowsCredentialStore.GetGatewayTarget(credentialNode, 3389, gatewayProfile);
Check(gatewayTarget == WindowsCredentialStore.GetGatewayTarget(credentialNode, 3389, normalizedGatewayProfile), "Gateway credential targets normalize gateway host and account identity");
Check(gatewayTarget != WindowsCredentialStore.GetGatewayTarget(credentialNode, 3389, changedGatewayProfile) && gatewayTarget != WindowsCredentialStore.GetGatewayTarget(credentialNode, 3389, changedGatewayAccount), "Gateway credential targets are bound to gateway host and account");
var separateGatewayRdp = new RdpConnectionOptions(GatewayHost: "gateway.example.test", GatewayUsage: RdpGatewayUsageMethod.Always, GatewayUsername: "gateway-ops", GatewayDomain: "EXAMPLE", UseConnectionCredentials: false);
var separateGatewayProfileText = MultiMonitorRdpProfile.Build("rdp.example.test", 3389, "rdp-user", "", null, separateGatewayRdp);
const string externalRdpPasswordFixture = "synthetic-rdp-password";
const string externalGatewayPasswordFixture = "synthetic-gateway-password";
var protectedRdpProfile = MultiMonitorRdpProfile.Build("rdp.example.test", 3389, "rdp-user",
    externalRdpPasswordFixture, externalGatewayPasswordFixture, separateGatewayRdp);
foreach (var credential in new[] { (Prefix: "password 51:b:", Value: externalRdpPasswordFixture),
    (Prefix: "gatewaypassword 51:b:", Value: externalGatewayPasswordFixture) })
{
    string encoded = protectedRdpProfile.Split("\r\n").Single(line => line.StartsWith(credential.Prefix, StringComparison.Ordinal))[credential.Prefix.Length..];
    Check(encoded.Length > 0 && encoded.Length % 2 == 0 && encoded.All(Uri.IsHexDigit),
        "External RDP binary credentials use the hexadecimal format required by MSTSC");
    byte[] decrypted = ProtectedData.Unprotect(Convert.FromHexString(encoded), null, DataProtectionScope.CurrentUser);
    try { Check(Encoding.Unicode.GetString(decrypted) == credential.Value, "External RDP hexadecimal credential decrypts to the supplied value"); }
    finally { CryptographicOperations.ZeroMemory(decrypted); }
}
Check(separateGatewayProfileText.Contains("gatewayusername:s:EXAMPLE\\gateway-ops", StringComparison.Ordinal), "External RDP profiles include the configured separate gateway account");
string[] separateGatewayProfileLines = separateGatewayProfileText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
Check(separateGatewayProfileLines.Count(line => line.StartsWith("gatewayusername:s:", StringComparison.Ordinal)) == 1 &&
      separateGatewayProfileLines.Count(line => line == "gatewayusername:s:EXAMPLE\\gateway-ops") == 1 &&
      separateGatewayProfileLines.Count(line => line.StartsWith("redirectclipboard:i:", StringComparison.Ordinal)) == 1,
    "Valid separate gateway credentials appear exactly once and do not inject additional RDP profile directives");
foreach (char control in new[] { '\r', '\n', '\0' })
{
    foreach (bool injectIntoDomain in new[] { false, true })
    {
        RdpConnectionOptions injectedOptions = injectIntoDomain
            ? separateGatewayRdp with { GatewayDomain = $"EXAMPLE{control}redirectclipboard:i:0" }
            : separateGatewayRdp with { GatewayUsername = $"gateway-ops{control}redirectclipboard:i:0" };
        try
        {
            _ = MultiMonitorRdpProfile.Build("rdp.example.test", 3389, "rdp-user", "", null, injectedOptions);
            throw new Exception($"Multi-monitor RDP profile accepted {(injectIntoDomain ? "gateway domain" : "gateway username")} control character U+{(int)control:X4}");
        }
        catch (ArgumentException ex) when (ex.Message.Contains("control character", StringComparison.OrdinalIgnoreCase)) { }
    }
}
Check(true, "Multi-monitor RDP profile rejects CR, LF, and NUL in both separate gateway username and domain before producing output");
Check(RdpPendingStartPolicy.IsActive(openInWindow: false, windowClosed: false, windowVisible: false, tabPresent: true) &&
      !RdpPendingStartPolicy.IsActive(openInWindow: false, windowClosed: false, windowVisible: false, tabPresent: false),
    "A pending embedded RDP start remains active while its tab exists and is canceled after the tab or session is removed");
Check(RdpPendingStartPolicy.IsActive(openInWindow: true, windowClosed: false, windowVisible: true, tabPresent: false) &&
      !RdpPendingStartPolicy.IsActive(openInWindow: true, windowClosed: true, windowVisible: false, tabPresent: false) &&
      !RdpPendingStartPolicy.IsActive(openInWindow: true, windowClosed: false, windowVisible: false, tabPresent: false),
    "A pending detached RDP start requires its window to remain visible and not closed");
var warnAuthenticationProfileText = MultiMonitorRdpProfile.Build("rdp.example.test", 3389, "rdp-user", "", null,
    separateGatewayRdp with { ServerAuthenticationLevel = RdpServerAuthenticationLevel.Warn });
Check(warnAuthenticationProfileText.Contains("authentication level:i:2", StringComparison.Ordinal),
    "External RDP profiles carry the selected server authentication policy");
string untrackedRdpProfilePath = Path.Combine(testDir, "untracked-multimonitor-session.rdp");
File.WriteAllText(untrackedRdpProfilePath, "test profile");
var untrackedRdpProcess = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
{
    UseShellExecute = false,
    CreateNoWindow = true,
    ArgumentList = { "/c", "ping -n 30 127.0.0.1 > nul" }
}) ?? throw new InvalidOperationException("Could not start the isolated process-retirement smoke fixture.");
bool untrackedRdpExited = await MultiMonitorRdpProfile.RetireUntrackedProcessAsync(untrackedRdpProcess,
    untrackedRdpProfilePath, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(3));
Check(untrackedRdpExited && !File.Exists(untrackedRdpProfilePath),
    "Failed multi-monitor session registration terminates its untracked process and deletes the temporary credential profile");
var storedRootKeyProfile = new SqlServerProfile("sql-smoke.example.test", "key-store-fixture", false, "smoke-user");
const string storedRootKeyFixture = "non-production-smoke-root-key";
try
{
    WindowsCredentialStore.SaveSqlConnectionListPassword(storedRootKeyProfile, storedRootKeyFixture);
    Check(WindowsCredentialStore.ReadSqlConnectionListPassword(storedRootKeyProfile)?.Password == storedRootKeyFixture,
        "An opted-in SQL connection-list key round-trips through the current user's Windows Credential Manager");
}
finally { WindowsCredentialStore.DeleteSqlConnectionListPassword(storedRootKeyProfile); }
Check(WindowsCredentialStore.ReadSqlConnectionListPassword(storedRootKeyProfile) is null,
    "Forgetting the SQL connection-list key removes it from the current user's Credential Manager");
var credentialRoundTripNode = new ConnectionNode { Id = Guid.NewGuid(), Protocol = "RDP", Host = "credential-roundtrip.invalid", Port = 3389 };
const string credentialFixturePassword = "waypoint-smoke-fixture-only";
const string gatewayFixturePassword = "waypoint-gateway-fixture-only";
try
{
    WindowsCredentialStore.Save(credentialRoundTripNode, "fixture-user", credentialFixturePassword);
    WindowsCredentialStore.SaveGatewayPassword(credentialRoundTripNode, gatewayFixturePassword, 3389, gatewayProfile);
    var storedCredential = WindowsCredentialStore.Read(credentialRoundTripNode, 3389, gatewayProfile);
    Check(WindowsCredentialStore.Exists(credentialRoundTripNode) && storedCredential is { Username: "fixture-user", Password: credentialFixturePassword, GatewayPassword: gatewayFixturePassword },
        "Windows Credential Manager saves and reads destination and separate gateway credentials");
    Check(WindowsCredentialStore.Read(credentialRoundTripNode, 3389, changedGatewayProfile)?.GatewayPassword is null,
        "A saved gateway password is not returned for a different gateway host");
}
finally
{
    WindowsCredentialStore.Delete(credentialRoundTripNode, 3389, gatewayProfile);
}
Check(!WindowsCredentialStore.Exists(credentialRoundTripNode) && WindowsCredentialStore.Read(credentialRoundTripNode) is null,
    "Forgetting a connection removes both destination and gateway credentials");
var diagnosticPath = Path.Combine(testDir, "logs");
var secretMarker = "dont-write-this-secret";
string diagnosticReference = DiagnosticLog.Write("SQL schema inspection failed", new InvalidOperationException(secretMarker), diagnosticPath);
var diagnosticText = File.ReadAllText(Directory.GetFiles(diagnosticPath).Single());
Check(diagnosticReference.Length == 8 && diagnosticText.Contains($"Ref {diagnosticReference}", StringComparison.Ordinal) &&
    !diagnosticText.Contains(secretMarker, StringComparison.Ordinal) && diagnosticText.Contains("InvalidOperationException", StringComparison.Ordinal),
    "Diagnostic logging exposes a correlatable reference while omitting exception messages and secrets");
DiagnosticLog.WriteTiming("RDP native disconnect request", TimeSpan.FromMilliseconds(250), diagnosticPath);
DiagnosticLog.WriteTiming("RDP teardown still pending", TimeSpan.FromSeconds(2), diagnosticPath);
DiagnosticLog.WriteCode("RDP disconnect event reason", 262, diagnosticPath);
diagnosticText = File.ReadAllText(Directory.GetFiles(diagnosticPath).Single());
Check(diagnosticText.Contains("RDP native disconnect request | Duration 250 ms", StringComparison.Ordinal) && diagnosticText.Contains("RDP teardown still pending | Duration 2000 ms", StringComparison.Ordinal) && diagnosticText.Contains("RDP disconnect event reason | Code 262", StringComparison.Ordinal) && !diagnosticText.Contains(secretMarker, StringComparison.Ordinal), "RDP diagnostics record redacted durations and numeric disconnect metadata");
vm.Search = "gateway";
var production = vm.FilteredRoots.Single();
Check(production.Name == "Production" && production.Children.Single().Children.Single().Name == "Gateway 01", "Search must preserve matching ancestors");
vm.Selected = production.Children.Single().Children.Single();
Check(vm.OpenCommand.CanExecute(null), "A connection can be opened");
ConnectionNode? requestedConnection = null;
vm.ConnectionRequested += node => requestedConnection = node;
vm.OpenCommand.Execute(null);
Check(ReferenceEquals(requestedConnection, vm.Selected), "Open requests the real protocol connection and never creates a simulated session");
Check(vm.Sessions.Count == 0 && vm.SessionCount == "0 sessions", "Unconnected requests do not create tabs");
vm.Search = "does-not-exist";
Check(!vm.FilteredRoots.Any(), "Unmatched search returns no nodes");
vm.RefreshCommand.Execute(null);
Check(vm.FilteredRoots.Count() == 3, "Refresh restores tree");
vm.Selected = vm.FilteredRoots.First();
Check(!vm.OpenCommand.CanExecute(null), "Folders cannot open as sessions");
vm.Selected = vm.FilteredRoots.First();
var inheritedFolder = vm.Selected;
vm.SetFolderDefaults(2222, "ops-user");
var inheritedHost = inheritedFolder.Children.First().Children.First();
var resolved = vm.GetEffectiveSettings(inheritedHost.Id)!;
Check(resolved.Port == 2222 && resolved.Username == "ops-user", "Folder defaults inherit to descendants");
inheritedHost.Port = 2022;
resolved = vm.GetEffectiveSettings(inheritedHost.Id)!;
Check(resolved.Port == 2022, "Connection port override wins over inherited default");
vm.Selected = vm.FilteredRoots.First();
vm.AddLocal("Temporary folder", "Folder", "");
Check(vm.FilteredRoots.First().Children.Any(n => n.Name == "Temporary folder"), "New folder is nested under selected folder");
vm.Search = "Temporary folder";
vm.Selected = vm.FilteredRoots.Single().Children.Single();
vm.AddLocal("Temporary host", "SSH", "example.test", 2222, "tester", sshOptions: testSshOptions);
vm.Search = "Temporary host";
Check(vm.FilteredRoots.Single().Children.Single().Children.Single().Host == "example.test", "Filtered folder selection retains its identity when adding a child");
var temporarySsh = vm.FilteredRoots.Single().Children.Single().Children.Single();
Check(temporarySsh.Port == 2222 && temporarySsh.Username == "tester" && temporarySsh.SshOptions == testSshOptions, "SSH creation accepts port, username and transport defaults");
var creationRdpOptions = new RdpConnectionOptions("CONTOSO", 1600, 900, 24, true, true, false, "gateway.example.test", RdpGatewayUsageMethod.Always, RdpGatewayAuthentication.Password, RdpAudioRedirection.PlayOnClient, false, true, false);
var creationVm = new WorkspaceViewModel(Path.Combine(testDir, "create-form-connections.json"));
var createdRdp = creationVm.AddLocal("Configured desktop", "RDP", "desktop.example.test", 3390, "CONTOSO\\operator", rdpOptions: creationRdpOptions);
Check(createdRdp.Username == "CONTOSO\\operator" && createdRdp.RdpOptions == creationRdpOptions && !createdRdp.InheritRdpOptions, "RDP creation persists username and explicit display, gateway, audio, security and redirection settings");
var destinationVm = new WorkspaceViewModel(Path.Combine(testDir, "create-destination-connections.json"));
var destinationParent = destinationVm.AddLocalToFolder("Customer", "Folder", "", null);
var destinationNested = destinationVm.AddLocalToFolder("Servers", "Folder", "", destinationParent.Id);
var placedHost = destinationVm.AddLocalToFolder("App server", "RDP", "app.example.test", destinationNested.Id);
Check(destinationVm.GetParentFolderId(placedHost.Id) == destinationNested.Id && destinationVm.GetFolderDisplayPath(destinationNested.Id).StartsWith("Customer", StringComparison.Ordinal) && destinationVm.GetFolderDisplayPath(destinationNested.Id).EndsWith("Servers", StringComparison.Ordinal), "Connection creation uses a selected destination and exposes its full folder path");
destinationVm.Selected = destinationParent;
var explicitRootHost = destinationVm.AddLocalToFolder("Root server", "RDP", "root.example.test", null);
Check(destinationVm.GetParentFolderId(explicitRootHost.Id) is null && destinationVm.AllRoots.Any(node => node.Id == explicitRootHost.Id), "Explicit top-level destination overrides the current tree selection");
destinationNested.IsExpanded = false;
destinationVm.Selected = placedHost;
Check(destinationVm.MoveSelected(destinationParent.Id) && destinationParent.IsExpanded && destinationVm.GetParentFolderId(placedHost.Id) == destinationParent.Id, "Moving a local connection opens its destination folder");
var recycledBeforeSql = destinationVm.AddLocal("Already recycled", "RDP", "recycled.example.test");
destinationVm.Selected = recycledBeforeSql;
Check(destinationVm.DeleteSelected(), "A local item can be placed in Recycle Bin before entering SQL mode");
int localActivityBeforeSql = destinationVm.Activity.Count;
int localRecycleCountBeforeSql = destinationVm.RecycledItems.Count;
var readOnlySqlNode = new ConnectionNode { Name = "SQL item", Protocol = "RDP", Host = "sql.example.test" };
var readOnlySqlFolder = new ConnectionNode { Name = "SQL folder", Protocol = "Folder" };
readOnlySqlFolder.Children.Add(readOnlySqlNode);
destinationVm.ShowSqlReadOnlyWorkspace([readOnlySqlFolder], "WayPointTest");
var sqlExpansionVm = new WorkspaceViewModel(Path.Combine(testDir, "sql-expansion-connections.json"));
var sqlExpandedFolder = new ConnectionNode { Name = "Expanded SQL folder", Protocol = "Folder", IsExpanded = true };
var sqlExpandedChild = new ConnectionNode { Name = "SQL child", Protocol = "RDP", Host = "sql-child.example.test" };
sqlExpandedFolder.Children.Add(sqlExpandedChild);
sqlExpansionVm.ShowSqlWorkspace([sqlExpandedFolder], "WayPointTest", writable: true);
sqlExpansionVm.FindById(sqlExpandedFolder.Id)!.IsExpanded = true;
var sqlTreeRefreshStateFolder = new ConnectionNode { Id = sqlExpandedFolder.Id, Name = sqlExpandedFolder.Name, Protocol = "Folder" };
sqlTreeRefreshStateFolder.Children.Add(new ConnectionNode { Id = sqlExpandedChild.Id, Name = sqlExpandedChild.Name, Protocol = "RDP", Host = sqlExpandedChild.Host });
sqlExpansionVm.ShowSqlWorkspace([sqlTreeRefreshStateFolder], "WayPointTest", writable: true);
Check(sqlExpansionVm.FindById(sqlExpandedFolder.Id)?.IsExpanded == true, "Refreshing a SQL tree preserves expanded folders by stable connection ID");
var reorderVm = new WorkspaceViewModel(Path.Combine(testDir, "sql-reorder-connections.json"));
var reorderFirst = new ConnectionNode { Name = "First", Protocol = "RDP", Host = "first.example.test" };
var reorderSecond = new ConnectionNode { Name = "Second", Protocol = "RDP", Host = "second.example.test" };
var reorderThird = new ConnectionNode { Name = "Third", Protocol = "RDP", Host = "third.example.test" };
reorderVm.ShowSqlWorkspace([reorderFirst, reorderSecond, reorderThird], "WayPointTest", writable: true);
reorderVm.Selected = reorderFirst;
var moveDownAfterSecond = reorderVm.ResolveMoveDestination(reorderSecond.Id, TreeDropPlacement.After);
Check(moveDownAfterSecond is { Position: 1, Parent: null }, "Moving a connection down one row resolves to the gap after its intended sibling");
var moveDownBeforeThird = reorderVm.ResolveMoveDestination(reorderThird.Id, TreeDropPlacement.Before);
Check(moveDownBeforeThird is { Position: 1, Parent: null }, "Moving a connection down before the next sibling keeps the requested insertion index");
destinationVm.Selected = readOnlySqlNode;
Check(!destinationVm.DuplicateCommand.CanExecute(null) && destinationVm.ToggleFavoriteCommand.CanExecute(null), "SQL mode blocks database mutations but keeps local favorites available");
int sqlFavoriteChanges = 0;
destinationVm.SqlFavoriteChanged += (_, _) => sqlFavoriteChanges++;
destinationVm.ToggleFavoriteCommand.Execute(null);
Check(readOnlySqlNode.IsFavorite && destinationVm.Favorites.Contains(readOnlySqlNode) && sqlFavoriteChanges == 1, "SQL favorites update and notify the local preference store");
int sqlRecentUpdates = 0;
destinationVm.SqlRecentChanged += _ => sqlRecentUpdates++;
destinationVm.AddRdpSession(readOnlySqlNode);
destinationVm.ShowRecent();
var visibleSqlRecent = destinationVm.RecentlyUsed.ToArray();
var visibleSqlRecentRoots = destinationVm.FilteredRoots.ToArray();
Check(visibleSqlRecent.Length == 1 && visibleSqlRecent[0].Id == readOnlySqlNode.Id && visibleSqlRecentRoots.Length == 1 && visibleSqlRecentRoots[0].Id == readOnlySqlNode.Id && sqlRecentUpdates == 1,
    $"SQL recent connections populate the active recent view and preference store (items={visibleSqlRecent.Length}, roots={visibleSqlRecentRoots.Length}, updates={sqlRecentUpdates})");
destinationVm.ShowAll();
ExpectReadOnly(() => destinationVm.AddLocalToFolder("Blocked item", "RDP", "blocked.example.test", null), "A connection was created in the SQL read-only workspace");
ExpectReadOnly(() => destinationVm.CreateFromTemplate(new ConnectionTemplate(), null, "Blocked template", "blocked.example.test"), "A template created a connection in the SQL read-only workspace");
ExpectReadOnly(() => destinationVm.UpdateSelected("Changed SQL item", "RDP", "changed.example.test"), "Connection properties changed in the SQL read-only workspace");
ExpectReadOnly(() => destinationVm.SetHostKeyFingerprint("changed fingerprint"), "The SQL host-key pin changed in the read-only workspace");
ExpectReadOnly(() => destinationVm.RenameSelected("Changed SQL item"), "A SQL connection was renamed in the read-only workspace");
ExpectReadOnly(() => destinationVm.DeleteSelected(), "A SQL connection was deleted in the read-only workspace");
ExpectReadOnly(() => destinationVm.MoveSelected(null), "A SQL connection was moved in the read-only workspace");
Check(!destinationVm.CanMoveSelectedToDropTarget(readOnlySqlFolder.Id, TreeDropPlacement.Into), "The SQL tree never advertises a writable drag target");
ExpectReadOnly(() => destinationVm.MoveSelectedToDropTarget(readOnlySqlFolder.Id, TreeDropPlacement.Into), "A SQL connection was drag-moved in the read-only workspace");
ExpectReadOnly(() => destinationVm.RestoreItem(recycledBeforeSql.Id), "A local recycle item was restored into the SQL workspace");
ExpectReadOnly(() => destinationVm.RestoreLast(), "The last local recycle item was restored into the SQL workspace");
ExpectReadOnly(() => destinationVm.Import("unavailable-import.json", readOnlySqlFolder.Id), "An import changed the SQL read-only workspace");
ExpectReadOnly(() => destinationVm.DuplicateCommand.Execute(null), "A SQL connection was duplicated in the read-only workspace");
destinationVm.Selected = readOnlySqlFolder;
ExpectReadOnly(() => destinationVm.SetFolderDefaults(2222, "blocked-user"), "SQL folder defaults changed in the read-only workspace");
ExpectReadOnly(() => destinationVm.UpdateSelectedFolder("Changed SQL folder", null, ""), "A SQL folder was edited in the read-only workspace");
destinationVm.Selected = readOnlySqlNode;
destinationVm.DetailNotes = "Blocked note";
Check(destinationVm.AllRoots.Single().Id == readOnlySqlFolder.Id && readOnlySqlFolder.Children.Single().Name == "SQL item" && readOnlySqlNode.IsFavorite && string.IsNullOrEmpty(readOnlySqlNode.Notes), "The SQL tree changes only for its user-local favorite preference");
Check(destinationVm.Activity.Count == localActivityBeforeSql && destinationVm.RecycledItems.Count == localRecycleCountBeforeSql, "SQL mutation attempts do not write local activity or recycle metadata");
destinationVm.ReturnToLocalWorkspace();
Check(destinationVm.AllRoots.Any(node => node.Id == destinationParent.Id) && destinationVm.AllRoots.Any(node => node.Id == explicitRootHost.Id) && destinationVm.FindById(recycledBeforeSql.Id) is null, "Returning from SQL read-only restores the unchanged local tree");
try { vm.AddLocal("", "SSH", "host"); throw new Exception("Empty name accepted"); } catch (ArgumentException) { }
try { vm.AddLocal("Host", "SSH", ""); throw new Exception("Empty host accepted"); } catch (ArgumentException) { }
vm.Selected = vm.FilteredRoots.Single().Children.Single().Children.Single();
Check(vm.DeleteSelected(), "Delete selected host");
Check(!vm.FilteredRoots.Any(), "Deleted host no longer matches search");
Check(vm.RestoreLast(), "Restore deleted host");
Check(vm.FilteredRoots.Single().Children.Single().Children.Single().Host == "example.test", "Restore preserves original parent and host");
var store = Path.Combine(testDir, "connections.json");
var reload = new WorkspaceViewModel(store);
Check(reload.FilteredRoots.SelectMany(a => a.Children).SelectMany(a => a.Children).Any(a => a.Host == "example.test"), "Store reloads persisted edits");
Check(FlattenNodes(reload.AllRoots).Single(node => node.Name == "Temporary host").SshOptions == testSshOptions, "SSH settings persist through local workspace reload");
var export = Path.Combine(testDir, "export.json"); reload.Export(export);
var imported = new WorkspaceViewModel(Path.Combine(testDir, "imported.json"));
EnsureSampleConnectionsForTest(imported);
int importedBaselineCount = FlattenNodes(imported.AllRoots).Count(node => !node.IsFolder);
int sourceExportCount = FlattenNodes(reload.AllRoots).Count(node => !node.IsFolder);
imported.Import(export);
Check(imported.ConnectionCount == $"{importedBaselineCount + sourceExportCount} connections", "Import appends the exported items while preserving the original tree");
Check(File.ReadAllText(export).TrimStart().StartsWith("[", StringComparison.Ordinal), "Explicit connection export remains portable JSON");
const string mRemotePassword = "NEVER_IMPORT_THIS_PASSWORD";
var mRemoteXml = Path.Combine(testDir, "mremote.xml");
File.WriteAllText(mRemoteXml, """
    <?xml version="1.0" encoding="utf-8"?>
    <Connections Name="Connections" Export="True" ConfVersion="2.6">
      <Node Name="Operations" Type="Container" Username="ops-user" Port="2222" Domain="LAB" Colors="Colors16Bit" RedirectDiskDrives="True" RedirectPrinters="True" RedirectSound="PlayOnRemote" UseCredSsp="False" RDPAuthenticationLevel="Warn" UseMultipleMonitors="True" RDGatewayUsageMethod="Always" RDGatewayHostname="gateway.example.test" RDGatewayUseConnectionCredentials="No" RDGatewayUsername="gateway-user" RDGatewayDomain="GATEWAY">
        <Node Name="App Server" Type="Connection" Hostname="app.example.test" Protocol="RDP" Username="ops-user" Port="3389" InheritUsername="True" InheritPort="True" InheritDomain="True" InheritColors="True" InheritRedirectDiskDrives="True" InheritRedirectPrinters="True" InheritRedirectSound="True" InheritUseCredSsp="True" InheritRDPAuthenticationLevel="True" InheritUseMultipleMonitors="True" InheritRDGatewayUsageMethod="True" InheritRDGatewayHostname="True" InheritRDGatewayUseConnectionCredentials="True" InheritRDGatewayUsername="True" InheritRDGatewayDomain="True" />
      </Node>
      <Node Name="Legacy colour" Type="Connection" Hostname="legacy.example.test" Protocol="RDP" Colors="Colors256" Resolution="Res1280x720" />
      <Node Name="Smart sized" Type="Connection" Hostname="smart.example.test" Protocol="RDP" Resolution="SmartSize" />
      <Node Name="Gateway" Type="Connection" Hostname="gateway.example.test" Protocol="SSH2" Username="ops-user" Password="NEVER_IMPORT_THIS_PASSWORD" Port="22" />
    </Connections>
    """.Replace("NEVER_IMPORT_THIS_PASSWORD", mRemotePassword, StringComparison.Ordinal));
var mRemoteImport = new WorkspaceViewModel(Path.Combine(testDir, "mremote-import.json"));
mRemoteImport.Import(mRemoteXml);
var importedOps = mRemoteImport.FilteredRoots.Single(node => node.Name == "Operations");
var importedRdp = importedOps.Children.Single();
var importedRdpEffective = mRemoteImport.GetEffectiveSettings(importedRdp.Id)!;
var importedRdpOptions = mRemoteImport.GetEffectiveRdpOptions(importedRdp.Id)!;
Check(importedRdpEffective.Port == 2222 && importedRdpEffective.Username == "ops-user", "mRemoteNG XML import preserves nested folders and port/user inheritance");
Check(importedRdpOptions.Domain == "LAB" && importedRdpOptions.GatewayHost == "gateway.example.test" && importedRdpOptions.ColorDepth == 16 && importedRdpOptions.RedirectDrives && importedRdpOptions.RedirectPrinters, "mRemoteNG XML import maps supported RDP gateway, domain, colour and redirection settings");
Check(importedRdpOptions.AudioRedirection == RdpAudioRedirection.PlayOnRemote && !importedRdpOptions.EnableNetworkLevelAuthentication && importedRdpOptions.UseMultipleMonitors, "mRemoteNG XML import preserves inherited audio, NLA and monitor settings");
Check(importedRdpOptions.ServerAuthenticationLevel == RdpServerAuthenticationLevel.Warn, "mRemoteNG XML import preserves inherited server-authentication policy");
Check(!importedRdpOptions.UseConnectionCredentials && importedRdpOptions.GatewayUsername == "gateway-user" && importedRdpOptions.GatewayDomain == "GATEWAY" && importedRdpOptions.GatewayAuthentication == RdpGatewayAuthentication.Password, "mRemoteNG XML gateway credential sharing and identity remain distinct from gateway authentication");
Check(mRemoteImport.FilteredRoots.Single(node => node.Name == "Legacy colour").RdpOptions is { ColorDepth: 8, DesktopWidth: 1280, DesktopHeight: 720 }, "mRemoteNG XML import preserves legacy colour depth and fixed display size");
Check(mRemoteImport.FilteredRoots.Single(node => node.Name == "Smart sized").RdpOptions.SmartSizing, "mRemoteNG XML import preserves SmartSize scaling behavior");
var importedSsh = mRemoteImport.FilteredRoots.Single(node => node.Name == "Gateway");
Check(importedSsh.Protocol == "SSH" && importedSsh.HostKeyFingerprint == "" && !File.ReadAllText(Path.Combine(testDir, "mremote-import.json")).Contains(mRemotePassword, StringComparison.Ordinal), "mRemoteNG XML import maps SSH2 but discards passwords and requires a new host key pin");
var nestedInheritanceXml = Path.Combine(testDir, "mremote-nested-inheritance.xml");
File.WriteAllText(nestedInheritanceXml, """
    <Connections>
      <Node Name="Outer" Type="Container" Port="2222" Username="outer-user" InheritPort="False" InheritUsername="False">
        <Node Name="Inherited inner" Type="Container" Port="3389" Username="stale-inner-user" InheritPort="True" InheritUsername="True">
          <Node Name="Inherits outer" Type="Connection" Hostname="outer-child.test" Protocol="SSH" Port="22" Username="stale-child-user" InheritPort="True" InheritUsername="True" />
        </Node>
        <Node Name="Explicit inner" Type="Container" Port="2200" Username="inner-user" InheritPort="False" InheritUsername="False">
          <Node Name="Inherits inner" Type="Connection" Hostname="inner-child.test" Protocol="SSH" Port="22" Username="stale-child-user" InheritPort="True" InheritUsername="True" />
        </Node>
      </Node>
    </Connections>
    """);
string nestedInheritanceLocalPath = Path.Combine(testDir, "mremote-nested-inheritance-local.json");
new LocalConnectionRepository(nestedInheritanceLocalPath).Save([], []);
var nestedInheritanceVm = new WorkspaceViewModel(nestedInheritanceLocalPath);
nestedInheritanceVm.Import(nestedInheritanceXml);
var outerFolder = nestedInheritanceVm.AllRoots.Single();
var inheritedInnerFolder = outerFolder.Children.Single(node => node.Name == "Inherited inner");
var inheritedOuterConnection = inheritedInnerFolder.Children.Single();
var explicitInnerFolder = outerFolder.Children.Single(node => node.Name == "Explicit inner");
var inheritedInnerConnection = explicitInnerFolder.Children.Single();
Check(inheritedInnerFolder.InheritPort && inheritedInnerFolder.DefaultPort is null && inheritedInnerFolder.InheritUsername && inheritedInnerFolder.DefaultUsername == "" &&
      nestedInheritanceVm.GetEffectiveSettings(inheritedOuterConnection.Id) is { Port: 2222, Username: "outer-user" } &&
      !explicitInnerFolder.InheritPort && explicitInnerFolder.DefaultPort == 2200 && !explicitInnerFolder.InheritUsername && explicitInnerFolder.DefaultUsername == "inner-user" &&
      nestedInheritanceVm.GetEffectiveSettings(inheritedInnerConnection.Id) is { Port: 2200, Username: "inner-user" },
    "mRemoteNG folder defaults honor inherited flags while explicit nested overrides remain effective");
var emptyPortXml = Path.Combine(testDir, "mremote-empty-port.xml");
File.WriteAllText(emptyPortXml, "<Connections><Node Name=\"Empty port\" Type=\"Connection\" Hostname=\"empty-port.test\" Protocol=\"RDP\" Port=\"\" InheritPort=\"True\" /></Connections>");
File.WriteAllText(Path.Combine(testDir, "mremote-missing-port.xml"), "<Connections><Node Name=\"Missing port\" Type=\"Connection\" Hostname=\"missing-port.test\" Protocol=\"RDP\" InheritPort=\"True\" /></Connections>");
string emptyFolderPortXml = Path.Combine(testDir, "mremote-empty-folder-port.xml");
string missingFolderPortXml = Path.Combine(testDir, "mremote-missing-folder-port.xml");
File.WriteAllText(emptyFolderPortXml, "<Connections><Node Name=\"Empty folder port\" Type=\"Container\" Port=\"\" InheritPort=\"True\" /></Connections>");
File.WriteAllText(missingFolderPortXml, "<Connections><Node Name=\"Missing folder port\" Type=\"Container\" InheritPort=\"True\" /></Connections>");
Check(MRemoteNgXmlCodec.Import(emptyPortXml).Single().Port is null &&
      MRemoteNgXmlCodec.Import(Path.Combine(testDir, "mremote-missing-port.xml")).Single().Port is null &&
      MRemoteNgXmlCodec.Import(emptyFolderPortXml).Single().DefaultPort is null &&
      MRemoteNgXmlCodec.Import(missingFolderPortXml).Single().DefaultPort is null,
    "Empty and missing mRemoteNG ports remain valid inheritance/default values");
var invalidImportWorkspacePath = Path.Combine(testDir, "mremote-invalid-port-destination", "connections.json");
var invalidImportVm = new WorkspaceViewModel(invalidImportWorkspacePath);
var invalidImportFolder = invalidImportVm.AddLocal("Import guard", "Folder", "");
var guardedIdsBeforeImport = FlattenNodes(invalidImportVm.AllRoots).Select(node => node.Id).ToHashSet();
var guardedBytesBeforeImport = File.ReadAllBytes(invalidImportWorkspacePath);
var invalidPortXml = Path.Combine(testDir, "mremote-invalid-port.xml");
foreach (string portText in new[] { "0", "65536", "-1", "notaport" })
foreach (string itemType in new[] { "Connection", "Container" })
foreach (string inheritedPort in new[] { "False", "True" })
{
    string connectionAttributes = itemType == "Connection" ? " Protocol=\"RDP\" Hostname=\"invalid-port.test\"" : "";
    File.WriteAllText(invalidPortXml, $"<Connections><Node Name=\"Invalid port\" Type=\"{itemType}\" Port=\"{portText}\" InheritPort=\"{inheritedPort}\"{connectionAttributes} /></Connections>");
    try
    {
        invalidImportVm.Import(invalidPortXml, invalidImportFolder.Id);
        throw new Exception($"An invalid {itemType} port '{portText}' with InheritPort={inheritedPort} was accepted");
    }
    catch (InvalidDataException) { }
    Check(FlattenNodes(invalidImportVm.AllRoots).Select(node => node.Id).ToHashSet().SetEquals(guardedIdsBeforeImport) &&
          File.ReadAllBytes(invalidImportWorkspacePath).SequenceEqual(guardedBytesBeforeImport),
        $"Rejecting {itemType} port '{portText}' with InheritPort={inheritedPort} leaves the destination tree and persisted bytes unchanged");
}
var splitAudioXml = Path.Combine(testDir, "mremote-split-audio.xml");
File.WriteAllText(splitAudioXml, """
    <Connections>
      <Node Name="Audio defaults" Type="Container" RedirectSound="PlayOnRemote" RedirectAudioCapture="False">
        <Node Name="Output inherits" Type="Connection" Hostname="output.test" Protocol="RDP" RedirectSound="DoNotPlay" RedirectAudioCapture="False" InheritRedirectSound="True" InheritRedirectAudioCapture="False" />
        <Node Name="Microphone inherits" Type="Connection" Hostname="microphone.test" Protocol="RDP" RedirectSound="DoNotPlay" RedirectAudioCapture="False" InheritRedirectSound="False" InheritRedirectAudioCapture="True" />
        <Node Name="Microphone explicit true" Type="Connection" Hostname="microphone-on.test" Protocol="RDP" RedirectSound="DoNotPlay" RedirectAudioCapture="True" InheritRedirectSound="False" InheritRedirectAudioCapture="False" />
      </Node>
    </Connections>
    """);
string splitAudioLocalPath = Path.Combine(testDir, "mremote-split-audio-local.json");
new LocalConnectionRepository(splitAudioLocalPath).Save([], []);
var splitAudioLocalVm = new WorkspaceViewModel(splitAudioLocalPath);
splitAudioLocalVm.Import(splitAudioXml);
var splitAudioFolder = splitAudioLocalVm.AllRoots.Single();
var xmlOutputInheritsNode = splitAudioFolder.Children.Single(node => node.Name == "Output inherits");
var xmlMicrophoneInheritsNode = splitAudioFolder.Children.Single(node => node.Name == "Microphone inherits");
var xmlMicrophoneExplicitNode = splitAudioFolder.Children.Single(node => node.Name == "Microphone explicit true");
Check(xmlOutputInheritsNode.InheritRdpAudioOutput && !xmlOutputInheritsNode.InheritRdpMicrophone &&
      !xmlMicrophoneInheritsNode.InheritRdpAudioOutput && xmlMicrophoneInheritsNode.InheritRdpMicrophone &&
      !xmlMicrophoneExplicitNode.InheritRdpMicrophone && xmlMicrophoneExplicitNode.RdpOptions.RedirectMicrophone &&
      splitAudioLocalVm.GetEffectiveRdpOptions(xmlOutputInheritsNode.Id) is { AudioRedirection: RdpAudioRedirection.PlayOnRemote, RedirectMicrophone: false } &&
      splitAudioLocalVm.GetEffectiveRdpOptions(xmlMicrophoneInheritsNode.Id) is { AudioRedirection: RdpAudioRedirection.Disabled, RedirectMicrophone: false } &&
      splitAudioLocalVm.GetEffectiveRdpOptions(xmlMicrophoneExplicitNode.Id) is { RedirectMicrophone: true },
    "mRemoteNG XML import preserves mixed audio-output and microphone inheritance plus explicit microphone true/false values");
var splitAudioFolderDefaults = splitAudioFolder.DefaultRdpOptions! with
{
    AudioRedirection = RdpAudioRedirection.PlayOnClient,
    RedirectMicrophone = true
};
splitAudioLocalVm.Selected = splitAudioFolder;
splitAudioLocalVm.UpdateSelectedFolder(splitAudioFolder.Name, splitAudioFolder.DefaultPort, splitAudioFolder.DefaultUsername, splitAudioFolderDefaults);
var splitAudioReload = new WorkspaceViewModel(splitAudioLocalPath);
var splitAudioReloadFolder = splitAudioReload.AllRoots.Single();
var reloadedOutputNode = splitAudioReloadFolder.Children.Single(node => node.Name == "Output inherits");
var reloadedMicrophoneNode = splitAudioReloadFolder.Children.Single(node => node.Name == "Microphone inherits");
var reloadedExplicitMicrophoneNode = splitAudioReloadFolder.Children.Single(node => node.Name == "Microphone explicit true");
Check(reloadedOutputNode.InheritRdpAudioOutput && !reloadedOutputNode.InheritRdpMicrophone &&
      !reloadedMicrophoneNode.InheritRdpAudioOutput && reloadedMicrophoneNode.InheritRdpMicrophone &&
      !reloadedExplicitMicrophoneNode.InheritRdpMicrophone && reloadedExplicitMicrophoneNode.RdpOptions.RedirectMicrophone &&
      splitAudioReload.GetEffectiveRdpOptions(reloadedOutputNode.Id) is { AudioRedirection: RdpAudioRedirection.PlayOnClient, RedirectMicrophone: false } &&
      splitAudioReload.GetEffectiveRdpOptions(reloadedMicrophoneNode.Id) is { AudioRedirection: RdpAudioRedirection.Disabled, RedirectMicrophone: true } &&
      splitAudioReload.GetEffectiveRdpOptions(reloadedExplicitMicrophoneNode.Id) is { RedirectMicrophone: true },
    "Independent audio inheritance survives local persistence and tracks folder default changes without overriding explicit values");
var legacyAudioProfile = new ConnectionNode
{
    Name = "Legacy audio defaults", Protocol = "Folder",
    DefaultRdpOptions = new RdpConnectionOptions(AudioRedirection: RdpAudioRedirection.PlayOnRemote, RedirectMicrophone: true),
    Children = new() { new ConnectionNode
    {
        Name = "Legacy inherited audio", Protocol = "RDP", Host = "legacy-audio.test", InheritRdpAudio = true,
        RdpOptions = new RdpConnectionOptions(AudioRedirection: RdpAudioRedirection.Disabled, RedirectMicrophone: false)
    } }
};
string legacyAudioJson = System.Text.Json.JsonSerializer.Serialize(new[] { LocalConnectionProfileDto.FromNode(legacyAudioProfile) })
    .Replace("\"InheritRdpAudioOutput\":true,", "", StringComparison.Ordinal)
    .Replace("\"InheritRdpMicrophone\":true,", "", StringComparison.Ordinal);
string legacyAudioPath = Path.Combine(testDir, "legacy-audio.json");
File.WriteAllText(legacyAudioPath, legacyAudioJson);
var legacyAudioVm = new WorkspaceViewModel(legacyAudioPath);
Check(legacyAudioVm.GetEffectiveRdpOptions(legacyAudioVm.AllRoots.Single().Children.Single().Id) is
    { AudioRedirection: RdpAudioRedirection.PlayOnRemote, RedirectMicrophone: true },
    "Legacy local profiles with only InheritRdpAudio continue to inherit both audio output and microphone settings");
var encryptedMRemoteXml = Path.Combine(testDir, "mremote-encrypted.xml");
File.WriteAllText(encryptedMRemoteXml, "<Connections FullFileEncryption=\"True\" />");
try { MRemoteNgXmlCodec.Import(encryptedMRemoteXml); throw new Exception("Fully encrypted mRemoteNG XML was accepted without a decryption flow"); } catch (InvalidDataException) { }
var unsafeMRemoteXml = Path.Combine(testDir, "mremote-unsafe.xml");
File.WriteAllText(unsafeMRemoteXml, "<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///C:/Windows/win.ini'>]><Connections>&e;</Connections>");
try { MRemoteNgXmlCodec.Import(unsafeMRemoteXml); throw new Exception("XML external entities were allowed"); } catch (System.Xml.XmlException) { }
var folderImport = new WorkspaceViewModel(Path.Combine(testDir, "folder-import.json"));
EnsureSampleConnectionsForTest(folderImport);
int folderImportBaselineCount = FlattenNodes(folderImport.AllRoots).Count(node => !node.IsFolder);
folderImport.AddLocal("Import destination", "Folder", "");
var importDestination = folderImport.FilteredRoots.Single(n => n.Name == "Import destination");
folderImport.Import(export, importDestination.Id);
Check(importDestination.Children.Count == 3 && folderImport.ConnectionCount == $"{folderImportBaselineCount + sourceExportCount} connections", "Folder import preserves imported hierarchy inside the selected folder");
imported.Search = "Application Server 01";
var importedGateway = imported.FilteredRoots.SelectMany(root => root.Children).SelectMany(folder => folder.Children).Single(node => node.Port == 2022);
var importedEffective = imported.GetEffectiveSettings(importedGateway.Id)!;
Check(importedEffective.Port == 2022 && importedEffective.Username == "ops-user", "Import preserves explicit port overrides and inherited usernames");
imported.Selected = importedGateway;
imported.DuplicateCommand.Execute(null);
var duplicateEffective = imported.GetEffectiveSettings(imported.Selected!.Id)!;
Check(duplicateEffective.Port == 2022 && duplicateEffective.Username == "ops-user" && imported.Selected.Id != importedGateway.Id, "Duplicate preserves effective connection properties with a fresh identifier");
imported.Search = "";
reload.Search = "Temporary host";
reload.Selected = reload.FilteredRoots.Single().Children.Single().Children.Single();
Check(reload.DeleteSelected(), "Delete persists to recycle bin");
var afterRestart = new WorkspaceViewModel(store);
Check(afterRestart.RestoreLast(), "Recycle bin restores after restart");
Check(new WorkspaceViewModel(store).FilteredRoots.SelectMany(a => a.Children).SelectMany(a => a.Children).Any(a => a.Host == "example.test"), "Restoration persists after restart");
var source = imported.FilteredRoots.First().Children.First().Children.First();
imported.Selected = imported.FilteredRoots.First(); imported.RenameSelected("Production systems");
Check(imported.FilteredRoots.Any(n => n.Name == "Production systems"), "Folder rename persists in filtered tree");
var targetFolder = imported.FilteredRoots.Skip(1).First();
imported.Selected = source;
Check(imported.MoveSelected(targetFolder.Id), "Move connection to a destination folder");
Check(imported.FilteredRoots.Skip(1).First().Children.Any(n => n.Name == source.Name), "Moved item appears under destination folder");
var targetSibling = targetFolder.Children.First();
imported.Selected = source;
Check(imported.CanMoveSelectedToDropTarget(targetSibling.Id, TreeDropPlacement.Before), "Tree drop preview accepts a valid before-sibling target");
Check(imported.MoveSelectedToDropTarget(targetSibling.Id, TreeDropPlacement.Before) && targetFolder.Children[0].Id == source.Id, "Tree drop inserts immediately before the indicated sibling");
imported.Selected = source;
Check(imported.MoveSelectedToDropTarget(targetSibling.Id, TreeDropPlacement.After) && targetFolder.Children.IndexOf(source) == targetFolder.Children.IndexOf(targetSibling) + 1, "Tree drop inserts immediately after the indicated sibling");
var branch = imported.FilteredRoots.First();
imported.Selected = source;
Check(imported.MoveSelectedToDropTarget(branch.Id, TreeDropPlacement.Into) && branch.Children.Any(n => n.Id == source.Id) && branch.IsExpanded, "Tree drop into a folder reparents and expands the destination");
source.DropPlacement = TreeDropPlacement.Before;
Check(!System.Text.Json.JsonSerializer.Serialize(source).Contains("DropPlacement", StringComparison.Ordinal), "Temporary tree drop feedback is excluded from saved connection data");
source.DropPlacement = TreeDropPlacement.None;
var transientRuntimeNode = new ConnectionNode
{
    Name = "Runtime serialization fixture", Protocol = "RDP", Host = "runtime.example.test",
    IsSelected = true, IsExpanded = true
};
string transientRuntimeJson = System.Text.Json.JsonSerializer.Serialize(LocalConnectionProfileDto.FromNode(transientRuntimeNode));
Check(!transientRuntimeJson.Contains("TerminalOutput", StringComparison.Ordinal) &&
      !transientRuntimeJson.Contains("SourceWorkspaceIdentity", StringComparison.Ordinal) &&
      !transientRuntimeJson.Contains("IsSelected", StringComparison.Ordinal) &&
      !transientRuntimeJson.Contains("IsExpanded", StringComparison.Ordinal) &&
      !typeof(ConnectionNode).GetProperties().Any(property => property.Name is nameof(ConnectionSession.IsRdpDisconnected) or nameof(ConnectionSession.LiveRdpControl) or nameof(ConnectionSession.TerminalOutput) or nameof(ConnectionSession.SourceWorkspaceIdentity) or "SessionPassword" or "SessionGatewayPassword"),
    "Connection profiles persist through an allowlist and own neither transient credentials nor protocol session state");
string dtoStorePath = Path.Combine(testDir, "dto-compatibility.json");
var legacyPersistedNode = new ConnectionNode
{
    Name = "Legacy persisted folder", Protocol = "Folder"
};
legacyPersistedNode.Children.Add(new ConnectionNode
{
    Name = "Persisted child", Protocol = "RDP", Host = "legacy-profile.example.test", Port = 3390,
    Username = "legacy-user", IsFavorite = true, Notes = "Preserve profile settings",
    RdpOptions = new RdpConnectionOptions(Domain: "EXAMPLE", RedirectClipboard: false, GatewayHost: "gateway.example.test"),
    SshOptions = new SshConnectionOptions(ConnectionTimeoutSeconds: 45, TerminalColumns: 160)
});
File.WriteAllText(dtoStorePath, System.Text.Json.JsonSerializer.Serialize(new[] { legacyPersistedNode }));
var compatibleProfiles = new LocalConnectionRepository(dtoStorePath).Load(dtoStorePath);
Check(compatibleProfiles.Count == 1 && compatibleProfiles[0].Name == legacyPersistedNode.Name &&
      compatibleProfiles[0].Children.Single().Name == "Persisted child" &&
      compatibleProfiles[0].Children.Single().RdpOptions == legacyPersistedNode.Children.Single().RdpOptions &&
      compatibleProfiles[0].Children.Single().SshOptions == legacyPersistedNode.Children.Single().SshOptions,
    "The persistence DTO reads existing ConnectionNode-shaped workspace files without losing nested profiles or options");
var dtoRepository = new LocalConnectionRepository(dtoStorePath);
dtoRepository.EstablishBaselineAfterRecovery();
dtoRepository.Save(compatibleProfiles, []);
string dtoPersistedJson = ProtectedStoreFile.Read(dtoStorePath);
var dtoReloaded = new LocalConnectionRepository(dtoStorePath).Load().Single();
Check(dtoPersistedJson.Contains("legacy-profile.example.test", StringComparison.Ordinal) &&
      !dtoPersistedJson.Contains("SessionPassword", StringComparison.Ordinal) &&
      !dtoPersistedJson.Contains("SessionGatewayPassword", StringComparison.Ordinal) &&
      dtoReloaded.Children.Single().RdpOptions == legacyPersistedNode.Children.Single().RdpOptions &&
      dtoReloaded.Children.Single().SshOptions == legacyPersistedNode.Children.Single().SshOptions,
    "The explicit local profile DTO preserves persisted fields while excluding runtime credentials from saved workspace data");
string dtoRecycleStorePath = Path.Combine(testDir, "dto-recycle-compatibility.json");
var dtoRecycleRepository = new LocalConnectionRepository(dtoRecycleStorePath);
dtoRecycleRepository.EstablishBaselineAfterRecovery();
var recycledProfile = compatibleProfiles[0].Children.Single();
dtoRecycleRepository.Save([], [(recycledProfile, compatibleProfiles[0].Id)]);
var dtoRecycleReloaded = new LocalConnectionRepository(dtoRecycleStorePath).LoadRecycleBin().Single();
string dtoRecycleJson = ProtectedStoreFile.Read(dtoRecycleStorePath + ".recycle.json");
Check(dtoRecycleReloaded.Node.Name == recycledProfile.Name && dtoRecycleReloaded.ParentId == compatibleProfiles[0].Id &&
      dtoRecycleReloaded.Node.RdpOptions == recycledProfile.RdpOptions && !dtoRecycleJson.Contains("SessionPassword", StringComparison.Ordinal),
    "Recycle-bin archives use the same profile DTO and preserve parent placement without credential fields");
string malformedDtoStorePath = Path.Combine(testDir, "malformed-dto-store.json");
File.WriteAllText(malformedDtoStorePath, "[{\"Name\":\"Malformed folder\",\"Protocol\":\"Folder\",\"Children\":null}]");
try
{
    new LocalConnectionRepository(malformedDtoStorePath).Load(malformedDtoStorePath);
    throw new Exception("A local profile with a null child list was accepted");
}
catch (InvalidDataException) { }
imported.Selected = branch;
Check(!imported.MoveSelected(branch.Children.First().Id), "Folder cannot move into its descendant");
var badStorePath = Path.Combine(testDir, "invalid-store.json");
var duplicateId = Guid.NewGuid();
File.WriteAllText(badStorePath, System.Text.Json.JsonSerializer.Serialize(new[]
{
    new ConnectionNode { Id = duplicateId, Name = "One", Protocol = "SSH", Host = "one.test" },
    new ConnectionNode { Id = duplicateId, Name = "Two", Protocol = "SSH", Host = "two.test" }
}));
var recoveredStore = new WorkspaceViewModel(badStorePath);
Check(!File.Exists(badStorePath) && Directory.GetFiles(testDir, "invalid-store.json.corrupt-*").Length == 1, "Structurally invalid store is preserved before recovery");
Check(IsProtectedFile(Directory.GetFiles(testDir, "invalid-store.json.corrupt-*").Single()), "Corrupt local store recovery copies are encrypted");
var backupStorePath = Path.Combine(testDir, "backup-store.json");
var backupNode = new ConnectionNode { Name = "Recovered host", Protocol = "SSH", Host = "recovered.test" };
File.WriteAllText(backupStorePath + ".bak", System.Text.Json.JsonSerializer.Serialize(new[] { backupNode }));
File.WriteAllText(backupStorePath, "not valid json");
var backupRecovery = new WorkspaceViewModel(backupStorePath);
Check(backupRecovery.FindById(backupNode.Id)?.Host == "recovered.test" && backupRecovery.StorageWarning?.Contains("backup", StringComparison.OrdinalIgnoreCase) == true, "Last valid backup is loaded after preserving a corrupt primary store");
Check(IsProtectedFile(backupStorePath) && IsProtectedFile(backupStorePath + ".bak"), "Backup recovery re-encrypts both the recovered primary and backup");
var legacyStorePath = Path.Combine(testDir, "legacy-store.json");
var legacyNode = new ConnectionNode { Name = "Legacy host", Protocol = "SSH", Host = "legacy-secret.example.test" };
File.WriteAllText(legacyStorePath, System.Text.Json.JsonSerializer.Serialize(new[] { legacyNode }));
var migratedLegacy = new WorkspaceViewModel(legacyStorePath);
Check(migratedLegacy.FindById(legacyNode.Id)?.Host == legacyNode.Host && IsProtectedFile(legacyStorePath) && IsProtectedFile(legacyStorePath + ".bak"), "Legacy plaintext connection stores migrate after validation and remain readable");
var legacyTemplatePath = Path.Combine(testDir, "legacy-templates.json");
File.WriteAllText(legacyTemplatePath, System.Text.Json.JsonSerializer.Serialize(new[] { template }));
Check(new LocalTemplateRepository(legacyTemplatePath).Load().Single().Name == template.Name && IsProtectedFile(legacyTemplatePath) && IsProtectedFile(legacyTemplatePath + ".bak"), "Legacy template metadata migrates to protected storage after validation");
var legacyViewPath = Path.Combine(testDir, "legacy-view.json");
var legacyViewVm = new WorkspaceViewModel(legacyViewPath);
legacyViewVm.SaveViewState();
File.WriteAllText(legacyViewPath + ".view.json", System.Text.Json.JsonSerializer.Serialize(new { ExpandedFolders = Array.Empty<Guid>(), SelectedId = (Guid?)null }));
_ = new WorkspaceViewModel(legacyViewPath);
Check(IsProtectedFile(legacyViewPath + ".view.json") && IsProtectedFile(legacyViewPath + ".view.json.bak"), "Legacy tree view preferences migrate with a protected recovery copy");
var exportedTemplatePath = Path.Combine(testDir, "portable-templates.json");
new LocalTemplateRepository(exportedTemplatePath, protect: false, migrateLegacy: false).Save([template]);
Check(File.ReadAllText(exportedTemplatePath).TrimStart().StartsWith("[", StringComparison.Ordinal) && new LocalTemplateRepository(exportedTemplatePath, protect: false, migrateLegacy: false).Load().Single().Name == template.Name, "Explicit template export stays portable JSON");
var foreignStorePath = Path.Combine(testDir, "unreadable-protected-store.json");
File.WriteAllText(foreignStorePath, "WAYPOINT-DPAPI-V1\n" + Convert.ToBase64String([1, 2, 3, 4]));
var foreignStore = new WorkspaceViewModel(foreignStorePath);
Check(!foreignStore.StorageWritable && File.Exists(foreignStorePath), "An undecryptable protected store is preserved and opened read-only");
var malformedProtectedPath = Path.Combine(testDir, "malformed-protected-store.json");
File.WriteAllText(malformedProtectedPath, "WAYPOINT-DPAPI-V1\nnot-base64!");
var malformedProtected = new WorkspaceViewModel(malformedProtectedPath);
Check(malformedProtected.StorageWritable && !File.Exists(malformedProtectedPath) && Directory.GetFiles(testDir, "malformed-protected-store.json.corrupt-*").Length == 1, "Malformed protected files are preserved before safe recovery");
var backupWorkspace = Path.Combine(testDir, "backup-workspace");
var backupConnectionsPath = Path.Combine(backupWorkspace, "connections.json");
var backupWorkspaceVm = new WorkspaceViewModel(backupConnectionsPath);
EnsureSampleConnectionsForTest(backupWorkspaceVm);
Check(backupWorkspaceVm.WorkspacePath == backupWorkspace, "The active local workspace path is exposed for status-bar diagnostics");
var backedConnection = backupWorkspaceVm.AllRoots.First().Children.First().Children.First();
var backupNodeOriginalHost = backedConnection.Host;
backupWorkspaceVm.Selected = backedConnection;
backupWorkspaceVm.SaveViewState();
var backupTemplateRepo = new LocalTemplateRepository(Path.Combine(backupWorkspace, "templates.json"));
backupTemplateRepo.Save([template]);
var archivePath = Path.Combine(testDir, "waypoint-test.waypointbackup");
WorkspaceBackupService.Create(backupWorkspace, archivePath);
Check(File.Exists(archivePath) && IsProtectedFile(backupConnectionsPath), "Workspace backup contains protected local records");
backupWorkspaceVm.UpdateSelected("Changed after backup", backedConnection.Protocol, "changed-after-backup.example.test");
var rollbackPath = WorkspaceBackupService.Restore(backupWorkspace, archivePath);
var backupReload = new WorkspaceViewModel(backupConnectionsPath);
Check(backupReload.FindById(backedConnection.Id)?.Host == backupNodeOriginalHost && File.Exists(Path.Combine(rollbackPath, "connections.json")), "Backup restore recovers prior workspace and retains a rollback copy");
Check(new WorkspaceViewModel(Path.Combine(rollbackPath, "connections.json")).FindById(backedConnection.Id)?.Host == "changed-after-backup.example.test", "Rollback copy retains the complete pre-restore connection state");
var backupWorkspaceFiles = new[] { "connections.json", "connections.json.bak", "connections.json.recycle.json", "connections.json.recent.json", "connections.json.activity.json", "connections.json.view.json", "templates.json", "templates.json.bak", "settings.json", "settings.json.bak" };
var backupWorkspaceBytesBeforePathChecks = backupWorkspaceFiles.Where(name => File.Exists(Path.Combine(backupWorkspace, name)))
    .ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(backupWorkspace, name)), StringComparer.Ordinal);
var backupAlias = Path.Combine(testDir, "backup-workspace-alias");
var junctionCommand = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{backupAlias}\" \"{backupWorkspace}\"")
{
    UseShellExecute = false,
    CreateNoWindow = true
};
using (var junctionProcess = Process.Start(junctionCommand) ?? throw new InvalidOperationException("Could not create the backup alias junction fixture."))
{
    if (!junctionProcess.WaitForExit(10000))
    {
        junctionProcess.Kill(entireProcessTree: true);
        throw new TimeoutException("Creating the backup alias junction fixture timed out.");
    }
    Check(junctionProcess.ExitCode == 0, "The no-administrator backup alias junction fixture is created");
}
try
{
    try
    {
        WorkspaceBackupService.Create(backupWorkspace, Path.Combine(backupAlias, "connections.json"));
        throw new Exception("A backup destination aliased to the live connection store was accepted");
    }
    catch (ArgumentException) { }
    Check(backupWorkspaceFiles.Where(name => File.Exists(Path.Combine(backupWorkspace, name)))
        .All(name => backupWorkspaceBytesBeforePathChecks[name].SequenceEqual(File.ReadAllBytes(Path.Combine(backupWorkspace, name)))),
        "A directory-junction backup destination cannot replace a live workspace store");
}
finally { Directory.Delete(backupAlias); }
var backupTempDestination = Path.Combine(testDir, "backup-temp-link-target.waypointbackup");
var backupTempSentinelPath = backupTempDestination + ".waypoint-tmp";
const string backupTempSentinelText = "pre-existing temp sentinel must survive backup creation";
File.WriteAllText(backupTempSentinelPath, backupTempSentinelText);
WorkspaceBackupService.Create(backupWorkspace, backupTempDestination);
Check(File.ReadAllText(backupTempSentinelPath) == backupTempSentinelText && File.Exists(backupTempDestination),
    "Backup creation uses a unique temporary name and leaves a pre-existing predictable-name sentinel untouched");
File.Delete(backupTempSentinelPath);
File.Delete(backupTempDestination);
var danglingBackupDestination = Path.Combine(testDir, "dangling-link-backup.waypointbackup");
var danglingBackupTarget = Path.Combine(testDir, "dangling-link-target.txt");
string? danglingBackupLink = null;
bool danglingSymlinkSupported = true;
bool danglingSymlinkAttempted = false;
bool danglingLinkSurvivedCreate = false;
WorkspaceBackupService.BackupTempCandidateObserver = candidate =>
{
    if (danglingSymlinkAttempted) return;
    danglingSymlinkAttempted = true;
    try
    {
        File.CreateSymbolicLink(candidate, danglingBackupTarget);
        danglingBackupLink = candidate;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
    {
        danglingSymlinkSupported = false;
    }
};
try { WorkspaceBackupService.Create(backupWorkspace, danglingBackupDestination); }
finally
{
    WorkspaceBackupService.BackupTempCandidateObserver = null;
    if (danglingBackupLink is not null)
    {
        danglingLinkSurvivedCreate = new FileInfo(danglingBackupLink).LinkTarget is not null;
        File.Delete(danglingBackupLink);
    }
}
if (danglingSymlinkSupported)
{
    Check(danglingLinkSurvivedCreate && !File.Exists(danglingBackupTarget) && File.Exists(danglingBackupDestination),
        "A dangling reparse-point temp candidate is rejected without creating or truncating its target");
}
else Console.WriteLine("SKIP: dangling symlink regression unavailable because Windows denied symlink creation; ordinary temp sentinel regression still ran.");
File.Delete(danglingBackupDestination);
var inflatedZipPath = Path.Combine(testDir, "inflated-length-mismatch.waypointbackup");
const int maxWorkspaceBackupEntryBytes = 32 * 1024 * 1024;
using (var inflatedZip = new ZipArchive(File.Create(inflatedZipPath), ZipArchiveMode.Create, leaveOpen: false))
{
    using (var manifestWriter = new StreamWriter(inflatedZip.CreateEntry("waypoint-backup.json").Open()))
        manifestWriter.Write(System.Text.Json.JsonSerializer.Serialize(new { Product = "WayPoint Connection Manager", Format = 1, Files = new[] { "connections.json" } }));
    using var inflatedEntry = inflatedZip.CreateEntry("connections.json", CompressionLevel.Optimal).Open();
    var inflatedPayload = new byte[maxWorkspaceBackupEntryBytes + 1];
    inflatedEntry.Write(inflatedPayload);
}
PatchZipEntryDeclaredLength(inflatedZipPath, "connections.json", maxWorkspaceBackupEntryBytes);
long largestStagedInflatedWrite = 0;
bool inflatedBackupRejected = false;
try
{
    WorkspaceBackupService.RestoreStageBytesWritten = bytes => largestStagedInflatedWrite = Math.Max(largestStagedInflatedWrite, bytes);
    WorkspaceBackupService.Restore(backupWorkspace, inflatedZipPath);
}
catch (InvalidDataException) { inflatedBackupRejected = true; }
finally { WorkspaceBackupService.RestoreStageBytesWritten = null; }
var backupWorkspaceBytesAfterZipAttack = backupWorkspaceFiles.Where(name => File.Exists(Path.Combine(backupWorkspace, name)))
    .ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(backupWorkspace, name)), StringComparer.Ordinal);
Check(inflatedBackupRejected && largestStagedInflatedWrite is > 0 and <= maxWorkspaceBackupEntryBytes &&
      backupWorkspaceBytesBeforePathChecks.Count == backupWorkspaceBytesAfterZipAttack.Count &&
      backupWorkspaceBytesBeforePathChecks.All(pair => backupWorkspaceBytesAfterZipAttack.TryGetValue(pair.Key, out var bytes) && pair.Value.SequenceEqual(bytes)) &&
      !Directory.EnumerateDirectories(backupWorkspace, ".waypoint-restore-*", SearchOption.TopDirectoryOnly).Any(),
    "Restore bounds actual decompressed bytes, rejects ZIP declared-length mismatches, and leaves stores untouched");
var interruptedRestoreWorkspace = Path.Combine(testDir, "interrupted-restore-workspace");
var interruptedRestoreStore = Path.Combine(interruptedRestoreWorkspace, "connections.json");
var interruptedRestoreVm = new WorkspaceViewModel(interruptedRestoreStore);
EnsureSampleConnectionsForTest(interruptedRestoreVm);
var interruptedRestoreNode = interruptedRestoreVm.AllRoots.First().Children.First().Children.First();
var interruptedRestoreOriginalHost = interruptedRestoreNode.Host;
new LocalConnectionRepository(interruptedRestoreStore).SaveRecentIds([interruptedRestoreNode.Id]);
new LocalConnectionRepository(interruptedRestoreStore).SaveActivity([new ActivityEntry(DateTimeOffset.UtcNow, "CONNECT", interruptedRestoreNode.Name)]);
interruptedRestoreVm.SaveViewState();
new LocalTemplateRepository(Path.Combine(interruptedRestoreWorkspace, "templates.json")).Save([template]);
new ApplicationSettingsStore(Path.Combine(interruptedRestoreWorkspace, "settings.json")).Save(new WayPointAppSettings("Dark"));
var workspaceStores = new[] { "connections.json", "connections.json.bak", "connections.json.recycle.json", "connections.json.recent.json", "connections.json.activity.json", "connections.json.view.json", "templates.json", "templates.json.bak", "settings.json", "settings.json.bak" };
var priorRestoreFiles = workspaceStores.Where(name => File.Exists(Path.Combine(interruptedRestoreWorkspace, name)))
    .ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(interruptedRestoreWorkspace, name)), StringComparer.Ordinal);
var interruptedRollback = Path.Combine(interruptedRestoreWorkspace, "pre-restore-test-recovery");
Directory.CreateDirectory(interruptedRollback);
foreach (var name in priorRestoreFiles.Keys) File.Copy(Path.Combine(interruptedRestoreWorkspace, name), Path.Combine(interruptedRollback, name));
var interruptedReplacementPayload = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["connections.json"] = ProtectedStoreFile.Read(interruptedRestoreStore),
    ["connections.json.bak"] = ProtectedStoreFile.Read(interruptedRestoreStore),
    ["connections.json.recycle.json"] = "[]",
    ["connections.json.recent.json"] = "[]",
    ["connections.json.activity.json"] = "[]",
    ["connections.json.view.json"] = "{}",
    ["templates.json"] = System.Text.Json.JsonSerializer.Serialize(new[] { template }),
    ["templates.json.bak"] = System.Text.Json.JsonSerializer.Serialize(new[] { template }),
    ["settings.json"] = System.Text.Json.JsonSerializer.Serialize(new WayPointAppSettings("Light")),
    ["settings.json.bak"] = System.Text.Json.JsonSerializer.Serialize(new WayPointAppSettings("Light"))
};
var stagedRestoreStores = new HashSet<string>(["connections.json", "templates.json", "settings.json", "settings.json.bak"], StringComparer.Ordinal);
bool interruptedRestoreRecoveredEveryPrefix = true;
for (int completedFileOperations = 1; completedFileOperations <= workspaceStores.Length; completedFileOperations++)
{
    foreach (var name in workspaceStores)
    {
        string target = Path.Combine(interruptedRestoreWorkspace, name);
        if (priorRestoreFiles.TryGetValue(name, out var originalBytes)) File.WriteAllBytes(target, originalBytes);
        else if (File.Exists(target)) File.Delete(target);
    }
    ProtectedStoreFile.Write(Path.Combine(interruptedRestoreWorkspace, ".waypoint-restore.txn"), System.Text.Json.JsonSerializer.Serialize(new { Version = 1, RollbackDirectory = Path.GetFileName(interruptedRollback), Committed = false }));
    for (int operation = 0; operation < completedFileOperations; operation++)
    {
        string name = workspaceStores[operation];
        string target = Path.Combine(interruptedRestoreWorkspace, name);
        if (stagedRestoreStores.Contains(name)) ProtectedStoreFile.Write(target, interruptedReplacementPayload[name]);
        else if (File.Exists(target)) File.Delete(target);
    }

    var recoveredRestoreVm = new WorkspaceViewModel(interruptedRestoreStore);
    var recoveredRestoreFiles = workspaceStores.Where(name => File.Exists(Path.Combine(interruptedRestoreWorkspace, name)))
        .ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(interruptedRestoreWorkspace, name)), StringComparer.Ordinal);
    bool recoveredPrefix = recoveredRestoreVm.FindById(interruptedRestoreNode.Id)?.Host == interruptedRestoreOriginalHost &&
        !File.Exists(Path.Combine(interruptedRestoreWorkspace, ".waypoint-restore.txn")) &&
        priorRestoreFiles.Count == recoveredRestoreFiles.Count &&
        priorRestoreFiles.All(pair => recoveredRestoreFiles.TryGetValue(pair.Key, out var bytes) && pair.Value.SequenceEqual(bytes));
    interruptedRestoreRecoveredEveryPrefix &= recoveredPrefix;
}
Check(interruptedRestoreRecoveredEveryPrefix, "Startup restores the complete protected workspace after simulated interruption at every replacement prefix, including deleted and newly created stores");
var diskFailureWorkspaceVm = new WorkspaceViewModel(backupConnectionsPath);
diskFailureWorkspaceVm.Selected = diskFailureWorkspaceVm.FindById(backedConnection.Id);
diskFailureWorkspaceVm.UpdateSelected("Changed before injected disk failure", backedConnection.Protocol, "disk-failure-rollback.example.test");
var preFailureHost = diskFailureWorkspaceVm.Selected?.Host;
var preFailureWorkspaceFiles = workspaceStores.Where(name => File.Exists(Path.Combine(backupWorkspace, name)))
    .ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(backupWorkspace, name)), StringComparer.Ordinal);
bool incompleteRollbackWasRetained = false;
try
{
    WorkspaceBackupService.RestoreFaultInjector = (phase, operation) =>
    {
        if ((phase == "restore" && operation == 2) || (phase == "rollback" && operation == 0))
            throw new IOException("Injected workspace disk failure.");
    };
    WorkspaceBackupService.Restore(backupWorkspace, archivePath);
}
catch (IOException)
{
    var restoreJournalPath = Path.Combine(backupWorkspace, ".waypoint-restore.txn");
    if (File.Exists(restoreJournalPath))
    {
        using var journal = System.Text.Json.JsonDocument.Parse(ProtectedStoreFile.Read(restoreJournalPath));
        string rollbackName = journal.RootElement.GetProperty("RollbackDirectory").GetString() ?? "";
        incompleteRollbackWasRetained = !journal.RootElement.GetProperty("Committed").GetBoolean() &&
            Directory.Exists(Path.Combine(backupWorkspace, rollbackName)) &&
            File.Exists(Path.Combine(backupWorkspace, rollbackName, "connections.json"));
    }
}
finally { WorkspaceBackupService.RestoreFaultInjector = null; }
if (incompleteRollbackWasRetained)
{
    using (LocalConnectionRepository.AcquireWorkspaceLock(backupConnectionsPath))
        WorkspaceBackupService.RecoverInterruptedRestore(backupWorkspace);
}
var afterDiskErrorRecovery = workspaceStores.Where(name => File.Exists(Path.Combine(backupWorkspace, name)))
    .ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(backupWorkspace, name)), StringComparer.Ordinal);
Check(incompleteRollbackWasRetained &&
    preFailureWorkspaceFiles.Count == afterDiskErrorRecovery.Count &&
    preFailureWorkspaceFiles.All(pair => afterDiskErrorRecovery.TryGetValue(pair.Key, out var bytes) && pair.Value.SequenceEqual(bytes)) &&
    !File.Exists(Path.Combine(backupWorkspace, ".waypoint-restore.txn")),
    "A disk error during restore rollback retains its protected journal and rollback files, and startup recovery restores the exact pre-restore workspace");
var sidecarRaceWorkspace = Path.Combine(testDir, "restore-sidecar-race");
var sidecarRaceStore = Path.Combine(sidecarRaceWorkspace, "connections.json");
var sidecarRaceVm = new WorkspaceViewModel(sidecarRaceStore);
EnsureSampleConnectionsForTest(sidecarRaceVm);
var sidecarRaceNode = sidecarRaceVm.AllRoots.First().Children.First().Children.First();
sidecarRaceVm.Selected = sidecarRaceNode;
var sidecarRaceRepository = new LocalConnectionRepository(sidecarRaceStore);
sidecarRaceRepository.SaveRecentIds([sidecarRaceNode.Id]);
sidecarRaceRepository.SaveActivity([new ActivityEntry(DateTimeOffset.UtcNow, "CONNECT", sidecarRaceNode.Name)]);
sidecarRaceVm.SaveViewState();
string sidecarRaceArchive = Path.Combine(testDir, "restore-sidecar-race.waypointbackup");
WorkspaceBackupService.Create(sidecarRaceWorkspace, sidecarRaceArchive);
sidecarRaceVm.UpdateSelected("Changed after sidecar backup", sidecarRaceNode.Protocol, "sidecar-after-backup.example.test");
using var restorePaused = new ManualResetEventSlim();
using var continueRestore = new ManualResetEventSlim();
using var sidecarWriterStarted = new ManualResetEventSlim();
Guid postRestoreSidecarId = Guid.NewGuid();
Task<string>? pausedRestore = null;
Task? waitingSidecarWriter = null;
try
{
    WorkspaceBackupService.RestoreFaultInjector = (phase, operation) =>
    {
        if (phase == "restore" && operation == 0)
        {
            restorePaused.Set();
            if (!continueRestore.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The sidecar/restore smoke test did not release the restore operation.");
        }
    };
    pausedRestore = Task.Run(() => WorkspaceBackupService.Restore(sidecarRaceWorkspace, sidecarRaceArchive));
    Check(restorePaused.Wait(TimeSpan.FromSeconds(5)), "Restore pauses while holding the workspace lock");
    waitingSidecarWriter = Task.Run(() =>
    {
        sidecarWriterStarted.Set();
        sidecarRaceRepository.SaveRecentIds([postRestoreSidecarId]);
        sidecarRaceRepository.SaveActivity([new ActivityEntry(DateTimeOffset.UtcNow, "CONNECT", "Post-restore sidecar")]);
        sidecarRaceRepository.SaveViewState([postRestoreSidecarId], postRestoreSidecarId);
    });
    Check(sidecarWriterStarted.Wait(TimeSpan.FromSeconds(2)), "The sidecar writer reaches the restore lock boundary");
    Thread.Sleep(150);
    Check(!waitingSidecarWriter.IsCompleted, "Recent-ID persistence waits until the multi-file restore releases its workspace lock");
}
finally
{
    continueRestore.Set();
    WorkspaceBackupService.RestoreFaultInjector = null;
}
Check(pausedRestore is not null && pausedRestore.Wait(TimeSpan.FromSeconds(10)), "The paused backup restore completes after the writer is serialized");
Check(waitingSidecarWriter is not null && waitingSidecarWriter.Wait(TimeSpan.FromSeconds(10)), "The recent-ID writer proceeds after restore completes");
var postRestoreViewState = sidecarRaceRepository.LoadViewState();
Check(sidecarRaceRepository.LoadRecentIds().SequenceEqual([postRestoreSidecarId]) &&
      sidecarRaceRepository.LoadActivity().Single().Item == "Post-restore sidecar" &&
      postRestoreViewState?.ExpandedFolders?.SequenceEqual([postRestoreSidecarId]) == true && postRestoreViewState.Value.SelectedId == postRestoreSidecarId,
    "Recent IDs, activity and view state commit after restore without losing a racing file replacement");
var invalidArchive = Path.Combine(testDir, "invalid-backup.waypointbackup");
File.WriteAllText(invalidArchive, "not a backup archive");
try { WorkspaceBackupService.Restore(backupWorkspace, invalidArchive); throw new Exception("Invalid backup archive was restored"); } catch (InvalidDataException) { }
Check(new WorkspaceViewModel(backupConnectionsPath).FindById(backedConnection.Id)?.Host == preFailureHost, "Invalid backup is rejected before changing workspace data");
var sqlRefreshStatePath = Path.Combine(testDir, "sql-refresh-state", "connections.json");
var sharedRecordId = Guid.NewGuid();
var sessionRegistry = new SessionWorkspaceState();
var sessionFromA = new ConnectionSession("A", "RDP", "a.example.test", sharedRecordId, "server-a|shared-db");
var sessionFromB = new ConnectionSession("B", "RDP", "b.example.test", sharedRecordId, "server-b|shared-db");
sessionRegistry.Add(sessionFromA); sessionRegistry.Add(sessionFromB);
Check(sessionRegistry.FindForConnection(sharedRecordId, "server-a|shared-db") == sessionFromA && sessionRegistry.FindForConnection(sharedRecordId, "server-b|shared-db") == sessionFromB,
    "Session lookup qualifies a repeated SQL record ID by its originating workspace");
var sqlRefreshState = new WorkspaceViewModel(sqlRefreshStatePath);
EnsureSampleConnectionsForTest(sqlRefreshState);
sqlRefreshState.ShowSqlWorkspace(sqlRefreshState.AllRoots.ToArray(), "Offline refresh check", writable: false, workspaceIdentity: "server-a|Offline refresh check");
sqlRefreshState.ShowFavorites();
var sqlStateFolder = sqlRefreshState.AllRoots.First().Children.First();
var sqlStateConnection = sqlStateFolder.Children.First();
sqlStateFolder.IsExpanded = true;
sqlRefreshState.Selected = sqlStateConnection;
sqlRefreshState.Search = sqlStateConnection.Name[..Math.Min(4, sqlStateConnection.Name.Length)];
var sqlReloadSnapshotFolder = new ConnectionNode { Id = sqlStateFolder.Id, Name = sqlStateFolder.Name, Protocol = "Folder", IsExpanded = false };
sqlReloadSnapshotFolder.Children.Add(new ConnectionNode { Id = sqlStateConnection.Id, Name = sqlStateConnection.Name, Protocol = sqlStateConnection.Protocol, Host = sqlStateConnection.Host });
sqlRefreshState.ShowSqlWorkspace([sqlReloadSnapshotFolder], "Offline refresh check", writable: false, workspaceIdentity: "server-a|Offline refresh check");
Check(sqlRefreshState.Search.Length > 0 && sqlRefreshState.Selected?.Id == sqlStateConnection.Id && sqlReloadSnapshotFolder.IsExpanded && sqlRefreshState.TreeMode == "Favorites", $"SQL refresh state: search={sqlRefreshState.Search}; selected={sqlRefreshState.Selected?.Id}/{sqlStateConnection.Id}; expanded={sqlReloadSnapshotFolder.IsExpanded}; mode={sqlRefreshState.TreeMode}");
sqlRefreshState.ShowSqlWorkspace([sqlReloadSnapshotFolder], "Offline refresh check", writable: false, workspaceIdentity: "server-b|Offline refresh check");
Check(sqlRefreshState.TreeMode == "All", "Switching to a different SQL workspace starts in All connections");

var importedSqlConnection = new ConnectionNode { Name = "Imported SQL host", Protocol = "SSH", Host = "imported.example.test" };
var importedSqlNested = new ConnectionNode { Name = "Nested", Protocol = "Folder", IsExpanded = false, Children = [importedSqlConnection] };
var importedSqlFolder = new ConnectionNode { Name = "Imported group", Protocol = "Folder", IsExpanded = false, Children = [importedSqlNested] };
var sqlImportVisibility = new WorkspaceViewModel(Path.Combine(testDir, "sql-import-visibility", "connections.json"));
sqlImportVisibility.ShowSqlWorkspace([importedSqlFolder], "SQL import visibility", writable: true,
    workspaceIdentity: "server-a|SQL import visibility");
sqlImportVisibility.ShowFavorites();
sqlImportVisibility.Search = "will-not-match";
var importedSqlRecord = new ConnectionNode
{
    Id = importedSqlConnection.Id,
    Name = importedSqlConnection.Name,
    Protocol = importedSqlConnection.Protocol,
    Host = importedSqlConnection.Host,
    SqlConstantId = "{" + importedSqlConnection.Id.ToString("D").ToUpperInvariant() + "}"
};
sqlImportVisibility.RevealImportedSqlConnections(
    [new SqlConnectionImportItem(importedSqlRecord, ["Imported group", "Nested"], null)], destinationFolderId: null);
Check(sqlImportVisibility.TreeMode == "All" && sqlImportVisibility.Search == "" &&
      sqlImportVisibility.FilteredRoots.Single().Id == importedSqlFolder.Id,
    "Revealing imported SQL connections clears filtering and restores the complete tree");
Check(importedSqlFolder.IsExpanded && importedSqlNested.IsExpanded && sqlImportVisibility.Selected?.Id == importedSqlConnection.Id,
    "Revealing an imported SQL connection expands its folder path and selects the new record");
Check(MainWindow.FormatSqlImportSummary(new SqlConnectionImportResult(4, 2, 1)) ==
      "Imported 4 connections; 2 existing connections skipped. Created 1 folder.",
    "SQL import confirmation reports imported, duplicate and created-folder counts clearly");

var importPreviewPath = Path.Combine(testDir, "sql-import-preview.json");
File.WriteAllText(importPreviewPath, System.Text.Json.JsonSerializer.Serialize(new object[]
{
    new { name = "Imported SSH", host = "ssh.example.test", username = "ops", protocol = "SSH" },
    new { connectionName = "Fixed template host", waypointConnectionTemplate = "Linux fixed" },
    new { name = "Invalid host type", host = 22, protocol = "SSH" }
}));
var importPreviewRows = WayPointConnectionImportFile.LoadForPreview(importPreviewPath);
Check(importPreviewRows.Count == 3 && importPreviewRows[0].Record?.Name == "Imported SSH" &&
      importPreviewRows[1].Record?.Host == "" && importPreviewRows[1].Record?.TemplateName == "Linux fixed" &&
      importPreviewRows[2].Record is null && importPreviewRows[2].Issue?.Contains("wrong value type", StringComparison.OrdinalIgnoreCase) == true,
    "SQL import preview retains valid manual and fixed-host template rows while reporting an invalid row in place");
var duplicateScanKeep = new ConnectionNode { Name = "Primary desktop", Protocol = "RDP", Host = " app01.example.test " };
var duplicateScanFolder = new ConnectionNode
{
    Name = "Linux",
    Protocol = "Folder",
    Children =
    [
        new ConnectionNode { Name = "App shell", Protocol = "SSH", Host = "APP01.EXAMPLE.TEST" },
        new ConnectionNode { Name = "No hostname", Protocol = "RDP", Host = " " },
        new ConnectionNode { Name = "Different server", Protocol = "RDP", Host = "app02.example.test" }
    ]
};
var duplicateScanCandidates = ConnectionDuplicateScanner.Capture([duplicateScanKeep, duplicateScanFolder]);
var duplicateScanGroups = ConnectionDuplicateScanner.FindDuplicates(duplicateScanCandidates);
Check(duplicateScanCandidates.Count == 4 && duplicateScanGroups.Count == 1 &&
      duplicateScanGroups[0].Host == "app01.example.test" && duplicateScanGroups[0].DuplicateCount == 1 &&
      ReferenceEquals(duplicateScanGroups[0].Records[0].Node, duplicateScanKeep) &&
      duplicateScanGroups[0].Records[1].Protocol == "SSH" && duplicateScanGroups[0].Records[1].FolderPath == "Linux",
    "Duplicate checks group trimmed, case-insensitive hostnames across protocols and folders, keeping the first tree record");
try { _ = WayPointConnectionImportFile.Load(importPreviewPath); throw new Exception("Strict SQL import load accepted an invalid row."); }
catch (InvalidDataException) { }
var sshImportIdentity = SqlImportIdentity.From(new ConnectionNode { Name = "Gateway", Protocol = "SSH", Host = "ssh.example.test", Username = "Ops" });
var sshImportIdentityCaseChange = SqlImportIdentity.From(new ConnectionNode { Name = "gateway", Protocol = "ssh2", Host = "SSH.EXAMPLE.TEST", Username = "ops" });
Check(!SqlImportIdentityComparer.Instance.Equals(sshImportIdentity, sshImportIdentityCaseChange),
    "SQL import preview and writer preserve case sensitivity for SSH usernames");
var rdpImportIdentity = SqlImportIdentity.From(new ConnectionNode { Name = "Desktop", Protocol = "RDP", Host = "rdp.example.test", Username = "Admin", RdpOptions = new RdpConnectionOptions("CORP") });
var rdpImportIdentityCaseChange = SqlImportIdentity.From(new ConnectionNode { Name = "desktop", Protocol = "rdp", Host = "RDP.EXAMPLE.TEST", Username = "admin", Port = 3389, RdpOptions = new RdpConnectionOptions("corp") });
Check(SqlImportIdentityComparer.Instance.Equals(rdpImportIdentity, rdpImportIdentityCaseChange),
    "SQL import preview shares the writer's case-insensitive identity rules for RDP fields and domain");
Check(MainWindow.FormatSqlImportSummary(new SqlConnectionImportResult(2, 0, 1), previewDuplicateCount: 3, invalidCount: 1) ==
      "Imported 2 connections; 3 existing or duplicate connections skipped. 1 invalid record not imported. Created 1 folder.",
    "SQL import summary combines preview skips, invalid rows, imported records and created folders");

var largeStorePath = Path.Combine(testDir, "large-store.json");
var largeImportPath = Path.Combine(testDir, "large-import.json");
var largeFolder = new ConnectionNode { Name = "Fleet", Protocol = "Folder", Children = new(Enumerable.Range(0, 5000).Select(i => new ConnectionNode { Name = $"Node {i:D5}", Protocol = "SSH", Host = $"host-{i:D5}.example.test" })) };
File.WriteAllText(largeImportPath, System.Text.Json.JsonSerializer.Serialize(new[] { largeFolder }));
var largeVm = new WorkspaceViewModel(largeStorePath);
EnsureSampleConnectionsForTest(largeVm);
int largeWorkspaceBaselineCount = FlattenNodes(largeVm.AllRoots).Count(node => !node.IsFolder);
largeVm.Import(largeImportPath);
string expectedLargeConnectionCount = $"{largeWorkspaceBaselineCount + 5000} connections";
Check(largeVm.ConnectionCount == expectedLargeConnectionCount, "Five thousand imported hosts are counted without losing existing items");
largeVm.Search = "Node 04999";
Check(largeVm.FilteredRoots.Single().Children.Single().Name == "Node 04999", "Large tree search retains only the matching path");
Check(new WorkspaceViewModel(largeStorePath).ConnectionCount == expectedLargeConnectionCount, "Large tree survives a workspace restart");
var publicationRequests = new LatestRequestGate();
var publicationWorkspaces = new WorkspaceGenerationGate();
string? activePublicationIdentity = "sql-a|connections";
var treePublication = new SqlTreePublicationGate(publicationRequests, publicationWorkspaces, () => activePublicationIdentity);
int publicationCallbacks = 0;
LatestRequest obsoletePublicationRequest = publicationRequests.BeginRequest();
LatestRequest currentPublicationRequest = publicationRequests.BeginRequest();
long currentPublicationWorkspace = publicationWorkspaces.Current;
Check(!treePublication.TryPublish(obsoletePublicationRequest.Generation, currentPublicationWorkspace, "SQL-A|CONNECTIONS", () => { publicationCallbacks++; return true; }) && publicationCallbacks == 0,
    "A superseded SQL tree request cannot invoke its publication callback");
Check(treePublication.TryPublish(currentPublicationRequest.Generation, currentPublicationWorkspace, " SQL-A|CONNECTIONS ", () => { publicationCallbacks++; return true; }) && publicationCallbacks == 1,
    "The current SQL tree request publishes when workspace generation and normalized identity match");

LatestRequest staleWorkspaceRequest = publicationRequests.BeginRequest();
long stalePublicationWorkspace = publicationWorkspaces.Current;
publicationWorkspaces.Advance();
Check(!treePublication.TryPublish(staleWorkspaceRequest.Generation, stalePublicationWorkspace, "sql-a|connections", () => { publicationCallbacks++; return true; }) && publicationCallbacks == 1,
    "A SQL tree result from an earlier workspace generation cannot publish");

LatestRequest wrongIdentityRequest = publicationRequests.BeginRequest();
activePublicationIdentity = "sql-b|connections";
Check(!treePublication.TryPublish(wrongIdentityRequest.Generation, publicationWorkspaces.Current, "sql-a|connections", () => { publicationCallbacks++; return true; }) && publicationCallbacks == 1,
    "A SQL tree result cannot publish into a different active SQL identity");

LatestRequest finalPublicationRequest = publicationRequests.BeginRequest();
Check(treePublication.TryPublish(finalPublicationRequest.Generation, publicationWorkspaces.Current, "SQL-B|CONNECTIONS", () => { publicationCallbacks++; return true; }) && publicationCallbacks == 2,
    "The SQL tree publication gate accepts the active identity after a workspace switch");
foreach (LatestRequest request in new[] { obsoletePublicationRequest, currentPublicationRequest, staleWorkspaceRequest, wrongIdentityRequest, finalPublicationRequest })
    publicationRequests.Complete(request.Generation);

WorkspaceViewModel? searchVmForHook = null;
var latestSearchTokens = new ConcurrentDictionary<string, CancellationToken>(StringComparer.Ordinal);
var searchPublishWaiters = new ConcurrentDictionary<string, TaskCompletionSource<(Action Publish, CancellationToken Token)>>(StringComparer.Ordinal);
var searchHooks = new ConnectionTreeSearchTestHooks(
    (_, _) => Task.CompletedTask,
    async (query, publish, token) =>
    {
        if (latestSearchTokens.TryGetValue(query, out CancellationToken latestToken) && latestToken == token && !token.IsCancellationRequested &&
            searchPublishWaiters.TryGetValue(query, out var waiter))
        {
            waiter.TrySetResult((publish, token));
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
    });
// The debounce hook runs synchronously from each Search update, so this captures the
// current request token before its background projection starts.
searchHooks = searchHooks with
{
    DelayAsync = (_, token) =>
    {
        if (searchVmForHook is not null) latestSearchTokens[searchVmForHook.Search] = token;
        return Task.CompletedTask;
    }
};
searchVmForHook = new WorkspaceViewModel(Path.Combine(testDir, "async-search-connections.json"), searchHooks);
searchVmForHook.AddLocal("Search Alpha", "SSH", "alpha.example.test");
searchVmForHook.AddLocal("Search Beta", "SSH", "beta.example.test");

TaskCompletionSource<(Action Publish, CancellationToken Token)> alphaSearchPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
searchPublishWaiters["Alpha"] = alphaSearchPublished;
searchVmForHook.Search = "Alpha";
var alphaSearch = await alphaSearchPublished.Task.WaitAsync(TimeSpan.FromSeconds(10));
alphaSearch.Publish();
Check(searchVmForHook.FilteredRoots.Select(node => node.Name).SequenceEqual(["Search Alpha"]),
    "The current asynchronous tree query publishes its matching connection");

TaskCompletionSource<(Action Publish, CancellationToken Token)> betaSearchPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
searchPublishWaiters["Beta"] = betaSearchPublished;
searchVmForHook.Search = "Beta";
Check(alphaSearch.Token.IsCancellationRequested, "A newer asynchronous tree query cancels the superseded request");
var betaSearch = await betaSearchPublished.Task.WaitAsync(TimeSpan.FromSeconds(10));
alphaSearch.Publish();
Check(searchVmForHook.FilteredRoots.Select(node => node.Name).SequenceEqual(["Search Alpha"]),
    "A late publication from query A cannot overwrite query B's current tree");
betaSearch.Publish();
Check(searchVmForHook.FilteredRoots.Select(node => node.Name).SequenceEqual(["Search Beta"]),
    "Query B replaces query A after its latest result is published");

ConnectionNode[] originalSearchRoots = searchVmForHook.AllRoots.ToArray();
searchVmForHook.Search = string.Empty;
Check(betaSearch.Token.IsCancellationRequested, "Clearing the query cancels the superseded filtered search");
Check(searchVmForHook.FilteredRoots.SequenceEqual(originalSearchRoots, ReferenceEqualityComparer.Instance),
    "Clearing the search synchronously restores the original hierarchical node references");
betaSearch.Publish();
alphaSearch.Publish();
Check(searchVmForHook.FilteredRoots.SequenceEqual(originalSearchRoots, ReferenceEqualityComparer.Instance),
    "Late query A and B publications cannot overwrite the cleared search results");

var modePublications = new SearchPublicationQueue();
var modeFavorite = new ConnectionNode { Name = "Mode needle favorite", Protocol = "SSH", Host = "favorite.example.test" };
var modeRecent = new ConnectionNode { Name = "Mode needle recent", Protocol = "SSH", Host = "recent.example.test" };
var modeVm = new WorkspaceViewModel(Path.Combine(testDir, "mode-search-connections.json"), modePublications.Hooks);
modeVm.ShowSqlWorkspace([modeFavorite, modeRecent], "Offline search mode", writable: false, workspaceIdentity: "offline-search-mode");
modeVm.SetSqlWorkspacePreferences([modeFavorite.Id], [modeRecent.Id]);
modeVm.Search = "Mode needle";
var allModeResult = await modePublications.NextAsync("Mode needle");
modeVm.ShowFavorites();
var favoriteModeResult = await modePublications.NextAsync("Mode needle");
allModeResult.Publish();
favoriteModeResult.Publish();
Check(modeVm.FilteredRoots.Select(node => node.Id).SequenceEqual([modeFavorite.Id]),
    "A mode change during a pending search reruns the query over Favorites and rejects the stale All result");
modeVm.ShowRecent();
var recentModeResult = await modePublications.NextAsync("Mode needle");
recentModeResult.Publish();
Check(modeVm.FilteredRoots.Select(node => node.Id).SequenceEqual([modeRecent.Id]),
    "A mode change during search reruns the query over the current Recent list");

var notePublications = new SearchPublicationQueue();
var notesVm = new WorkspaceViewModel(Path.Combine(testDir, "notes-search-connections.json"), notePublications.Hooks);
var notesSearchNode = notesVm.AddLocal("Description search target", "SSH", "notes.example.test");
notesVm.Selected = notesSearchNode;
notesVm.DetailNotes = "original-description-marker";
notesVm.Search = "original-description-marker";
var originalNotesResult = await notePublications.NextAsync("original-description-marker");
originalNotesResult.Publish();
Check(notesVm.FilteredRoots.Single().Id == notesSearchNode.Id,
    "Asynchronous search includes the current connection description");
notesVm.DetailNotes = "replacement-description";
var editedNotesResult = await notePublications.NextAsync("original-description-marker");
editedNotesResult.Publish();
Check(!notesVm.FilteredRoots.Any(),
    "Editing Notes while a filter is active schedules a fresh snapshot and removes the stale match");

var selectionPublications = new SearchPublicationQueue();
var selectedSearchNode = new ConnectionNode { Name = "Selection needle first", Protocol = "SSH", Host = "first.example.test" };
var nextSelectedSearchNode = new ConnectionNode { Name = "Selection needle second", Protocol = "SSH", Host = "second.example.test" };
var selectionSearchFolder = new ConnectionNode
{
    Name = "Selection fixture",
    Protocol = "Folder",
    IsExpanded = false,
    Children = new([selectedSearchNode, nextSelectedSearchNode])
};
var selectionVm = new WorkspaceViewModel(Path.Combine(testDir, "selection-search-connections.json"), selectionPublications.Hooks);
selectionVm.ShowSqlWorkspace([selectionSearchFolder], "Offline selection", writable: false, workspaceIdentity: "offline-search-selection");
selectionVm.Selected = selectedSearchNode;
selectionVm.Search = "Selection needle";
var selectionResult = await selectionPublications.NextAsync("Selection needle");
selectionVm.Selected = nextSelectedSearchNode;
selectionResult.Publish();
var selectedFilteredFolder = selectionVm.FilteredRoots.Single();
Check(selectedFilteredFolder.IsExpanded && !selectionSearchFolder.IsExpanded &&
      selectedFilteredFolder.Children.Any(node => ReferenceEquals(node, nextSelectedSearchNode) && node.IsSelected) &&
      !selectedSearchNode.IsSelected,
    "Filtered ancestors expand without changing saved expansion, and selection changes remain bound to the live node");
selectionVm.Search = string.Empty;
Check(selectionVm.FilteredRoots.SequenceEqual([selectionSearchFolder], ReferenceEqualityComparer.Instance) &&
      selectionVm.FilteredRoots.Single().Children.SequenceEqual([selectedSearchNode, nextSelectedSearchNode], ReferenceEqualityComparer.Instance) &&
      !selectionVm.FilteredRoots.Single().IsExpanded,
    "Clearing a filtered hierarchy restores the original folder, children, and expansion state");

var snapshotDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var snapshotPublications = new SearchPublicationQueue((_, _) => snapshotDelay.Task);
var snapshotLeaf = new ConnectionNode { Name = "Original snapshot marker", Protocol = "SSH", Host = "snapshot.example.test" };
var snapshotAddedLeaf = new ConnectionNode { Name = "Original snapshot marker added later", Protocol = "SSH", Host = "later.example.test" };
var snapshotFolder = new ConnectionNode
{
    Name = "Snapshot fixture",
    Protocol = "Folder",
    IsExpanded = false,
    Children = new([snapshotLeaf])
};
var snapshotVm = new WorkspaceViewModel(Path.Combine(testDir, "immutable-search-connections.json"), snapshotPublications.Hooks);
snapshotVm.ShowSqlWorkspace([snapshotFolder], "Offline immutable snapshot", writable: false, workspaceIdentity: "offline-immutable-search");
snapshotVm.Search = "Original snapshot marker";
snapshotLeaf.Name = "Renamed after search capture";
snapshotFolder.Children.Add(snapshotAddedLeaf);
snapshotDelay.SetResult();
var immutableSearchResult = await snapshotPublications.NextAsync("Original snapshot marker");
immutableSearchResult.Publish();
var immutableFilteredFolder = snapshotVm.FilteredRoots.Single();
Check(immutableFilteredFolder.Children.Count == 1 && ReferenceEquals(immutableFilteredFolder.Children.Single(), snapshotLeaf) &&
      snapshotLeaf.Name == "Renamed after search capture" && snapshotFolder.Children.Count == 2,
    "An in-flight filter uses its immutable snapshot after live node fields and children change");
snapshotVm.Search = string.Empty;
Check(snapshotVm.FilteredRoots.SequenceEqual([snapshotFolder], ReferenceEqualityComparer.Instance) &&
      snapshotFolder.Children.SequenceEqual([snapshotLeaf, snapshotAddedLeaf], ReferenceEqualityComparer.Instance) &&
      !snapshotFolder.IsExpanded,
    "Clearing after tree mutation returns the complete live hierarchy without losing expansion state");

var fiftyThousandSearchRoot = new ConnectionNode
{
    Name = "Large search fixture",
    Protocol = "Folder",
    Children = new(Enumerable.Range(0, 50_000).Select(index => new ConnectionNode
    {
        Name = $"Synthetic host {index:D5}",
        Protocol = "SSH",
        Host = $"synthetic-{index:D5}.example.test"
    }))
};
Stopwatch largeSearchTimer = Stopwatch.StartNew();
var largeSearchInput = ConnectionTreeProjection.CaptureSearchInput([fiftyThousandSearchRoot]);
var largeSearchResult = ConnectionTreeProjection.Search(
    largeSearchInput.Snapshot, "Synthetic host 49999", "All", [], null, CancellationToken.None);
largeSearchTimer.Stop();
Check(largeSearchInput.Snapshot.Single().Children.Count == 50_000 &&
      largeSearchResult.Roots.Single().Children.Single().Name == "Synthetic host 49999",
    "Immutable tree snapshot and filtering return the target in a 50,000-connection hierarchy");
Console.WriteLine($"INFO: immutable search snapshot and filter over 50,000 connection nodes took {largeSearchTimer.Elapsed.TotalMilliseconds:F1} ms (headless; not a WPF responsiveness measurement).");

Directory.Delete(testDir, true);
Console.WriteLine("All workspace smoke checks passed.");

sealed class FakeSqlWorkspaceMutationWriter : ISqlWorkspaceMutationWriter
{
    internal int Writes { get; private set; }
    internal Func<CancellationToken, Task>? BeforeWrite { get; set; }
    internal Exception? FailureAfterWrite { get; init; }
    internal Guid DeleteConnectionsBatchId { get; init; } = Guid.NewGuid();

    public Task CreateWithCredentialsAsync(ConnectionNode node, ConnectionNode? parent, string actor,
        SqlCredentialWriteInput credentialInput, CancellationToken cancellationToken) => CompleteWriteAsync(cancellationToken);
    public Task UpdateAsync(ConnectionNode node, string actor, CancellationToken cancellationToken) => CompleteWriteAsync(cancellationToken);
    public Task MoveAsync(ConnectionNode node, ConnectionNode? destination, int position, string actor, CancellationToken cancellationToken) => CompleteWriteAsync(cancellationToken);
    public async Task<bool> SortAlphanumericallyAsync(IReadOnlyList<ConnectionNode> roots, string actor, CancellationToken cancellationToken)
    {
        await CompleteWriteAsync(cancellationToken);
        return true;
    }
    public async Task<SqlConnectionImportResult> ImportConnectionsAsync(IReadOnlyList<SqlConnectionImportItem> items,
        ConnectionNode? destination, CancellationToken cancellationToken)
    {
        await CompleteWriteAsync(cancellationToken);
        return new SqlConnectionImportResult(items.Count, 0, 0);
    }
    public async Task<Guid> DeleteSubtreeAsync(ConnectionNode selected, string actor, CancellationToken cancellationToken)
    {
        await CompleteWriteAsync(cancellationToken);
        return Guid.NewGuid();
    }
    public async Task<Guid> DeleteConnectionsAsync(IReadOnlyList<ConnectionNode> connections, string actor, CancellationToken cancellationToken)
    {
        await CompleteWriteAsync(cancellationToken);
        return DeleteConnectionsBatchId;
    }
    public async Task<int> RestoreAsync(SqlArchiveBatch archiveBatch, string actor, CancellationToken cancellationToken)
    {
        await CompleteWriteAsync(cancellationToken);
        return 1;
    }

    private async Task CompleteWriteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Writes++;
        if (BeforeWrite is not null) await BeforeWrite(cancellationToken);
        if (FailureAfterWrite is not null) throw FailureAfterWrite;
    }
}

sealed class BoundedDataTableReader(DataTable table, bool supportsCharacterStreaming = true) : DbDataReader
{
    private int rowIndex = -1;
    private bool closed;
    internal int StringBufferReadCount { get; private set; }
    internal int GetStringCallCount { get; private set; }

    public override int Depth => 0;
    public override int FieldCount => table.Columns.Count;
    public override bool HasRows => table.Rows.Count > 0;
    public override bool IsClosed => closed;
    public override int RecordsAffected => -1;
    public override object this[int ordinal] => GetValue(ordinal);
    public override object this[string name] => GetValue(GetOrdinal(name));
    public override void Close() => closed = true;
    public override bool Read() => !closed && ++rowIndex < table.Rows.Count;
    public override bool NextResult() => false;
    public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;
    public override string GetName(int ordinal) => table.Columns[ordinal].ColumnName;
    public override int GetOrdinal(string name)
    {
        for (int index = 0; index < FieldCount; index++)
            if (string.Equals(GetName(index), name, StringComparison.OrdinalIgnoreCase)) return index;
        throw new IndexOutOfRangeException(name);
    }
    public override Type GetFieldType(int ordinal) => table.Columns[ordinal].DataType;
    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
    public override object GetValue(int ordinal) => table.Rows[rowIndex][ordinal];
    public override int GetValues(object[] values)
    {
        int count = Math.Min(values.Length, FieldCount);
        for (int index = 0; index < count; index++) values[index] = GetValue(index);
        return count;
    }
    public override string GetString(int ordinal)
    {
        GetStringCallCount++;
        return (string)GetValue(ordinal);
    }
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        if (!supportsCharacterStreaming) throw new InvalidCastException("This reader cannot stream character lengths.");
        string value = (string)GetValue(ordinal);
        if (buffer is null) return value.Length;
        if (dataOffset >= value.Length) return 0;
        int count = Math.Min(length, value.Length - checked((int)dataOffset));
        StringBufferReadCount++;
        value.CopyTo(checked((int)dataOffset), buffer, bufferOffset, count);
        return count;
    }
    public override bool GetBoolean(int ordinal) => Convert.ToBoolean(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        byte[] value = (byte[])GetValue(ordinal);
        if (buffer is null) return value.Length;
        if (dataOffset >= value.Length) return 0;
        int count = Math.Min(length, value.Length - checked((int)dataOffset));
        Array.Copy(value, checked((int)dataOffset), buffer, bufferOffset, count);
        return count;
    }
    public override char GetChar(int ordinal) => Convert.ToChar(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override DateTime GetDateTime(int ordinal) => Convert.ToDateTime(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override float GetFloat(int ordinal) => Convert.ToSingle(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override Guid GetGuid(int ordinal) => GetValue(ordinal) is Guid value ? value : Guid.Parse(GetString(ordinal));
    public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
    public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
}

sealed class SearchPublicationQueue
{
    private readonly ConcurrentQueue<(string Query, Action Publish, CancellationToken Token)> pending = new();
    private readonly SemaphoreSlim arrivals = new(0);

    public SearchPublicationQueue(Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Hooks = new ConnectionTreeSearchTestHooks(
            delay ?? ((_, _) => Task.CompletedTask),
            (query, publish, token) =>
            {
                // Intentionally retain the action without checking its token. This
                // simulates a dispatcher callback already queued when a request is
                // superseded; the action itself must enforce latest-wins.
                pending.Enqueue((query, publish, token));
                arrivals.Release();
                return Task.CompletedTask;
            });
    }

    public ConnectionTreeSearchTestHooks Hooks { get; }

    public async Task<(Action Publish, CancellationToken Token)> NextAsync(string query)
    {
        if (!await arrivals.WaitAsync(TimeSpan.FromSeconds(10)))
            throw new TimeoutException($"No asynchronous search result arrived for query '{query}'.");
        if (!pending.TryDequeue(out var result))
            throw new InvalidOperationException("The search publication notification was missing its queued callback.");
        if (!string.Equals(result.Query, query, StringComparison.Ordinal))
            throw new InvalidOperationException($"Expected search query '{query}' but received '{result.Query}'.");
        return (result.Publish, result.Token);
    }
}
