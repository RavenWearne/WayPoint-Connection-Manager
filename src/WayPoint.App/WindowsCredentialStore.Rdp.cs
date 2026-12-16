using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WayPoint.App;

public static partial class WindowsCredentialStore
{
    private static readonly Dictionary<string, RdpLeaseState> rdpLeases = new(StringComparer.OrdinalIgnoreCase);
    private sealed record RdpLeaseState(string Marker, IntPtr Previous, string Fingerprint)
    {
        internal int References = 1;
    }

    // MSTSC reads TERMSRV generic credentials, rather than WayPoint's own vault targets.
    // Keep the original native record so attributes and persistence are restored exactly.
    internal static IDisposable LeaseRdpCredential(string host, string username, string password)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsControl) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new ArgumentException("An RDP endpoint, username and password are required for credential handoff.");
        string target = "TERMSRV/" + host.Trim();
        byte[] blob = Encoding.Unicode.GetBytes(password);
        try
        {
            if (blob.Length > MaximumBlobBytes) throw new ArgumentException("The RDP credential exceeds the Windows supported size.");
            string fingerprint = Convert.ToHexString(HMACSHA256.HashData(blob, Encoding.Unicode.GetBytes(username)));
            lock (rdpLeases)
            {
                if (rdpLeases.TryGetValue(target, out var active))
                {
                    if (active.Fingerprint != fingerprint) throw new InvalidOperationException("An all-monitor session for this host is already using another account. Close that session first.");
                    active.References++;
                    return new RdpCredentialLease(target);
                }
                IntPtr previous = IntPtr.Zero;
                if (!CredRead(target, Generic, 0, out previous) && Marshal.GetLastWin32Error() != ErrorNotFound)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                string marker = "WayPoint temporary RDP " + Guid.NewGuid().ToString("N");
                IntPtr buffer = Marshal.AllocHGlobal(blob.Length);
                try
                {
                    Marshal.Copy(blob, 0, buffer, blob.Length);
                    var credential = new NativeCredential { Type = Generic, TargetName = target, UserName = username,
                        Comment = marker, CredentialBlob = buffer, CredentialBlobSize = (uint)blob.Length, Persist = 1 };
                    if (!CredWrite(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    rdpLeases.Add(target, new(marker, previous, fingerprint));
                }
                catch { if (previous != IntPtr.Zero) CredFree(previous); throw; }
                finally
                {
                    for (int index = 0; index < blob.Length; index++) Marshal.WriteByte(buffer, index, 0);
                    Marshal.FreeHGlobal(buffer);
                }
                return new RdpCredentialLease(target);
            }
        }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    private sealed class RdpCredentialLease(string target) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (rdpLeases)
            {
                if (disposed) return;
                disposed = true;
                if (!rdpLeases.TryGetValue(target, out var state) || --state.References != 0) return;
                try
                {
                    // Do not undo a credential changed by the user or another application.
                    if (!CredRead(target, Generic, 0, out var current))
                    {
                        if (Marshal.GetLastWin32Error() != ErrorNotFound) throw new Win32Exception(Marshal.GetLastWin32Error());
                        return;
                    }
                    try { if (Marshal.PtrToStructure<NativeCredential>(current).Comment != state.Marker) return; }
                    finally { CredFree(current); }
                    if (state.Previous == IntPtr.Zero) DeleteTarget(target);
                    else
                    {
                        var previous = Marshal.PtrToStructure<NativeCredential>(state.Previous);
                        if (!CredWrite(ref previous, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                }
                catch (Win32Exception ex) { DiagnosticLog.Write("Temporary RDP credential cleanup failed", ex); }
                finally
                {
                    if (state.Previous != IntPtr.Zero) CredFree(state.Previous);
                    rdpLeases.Remove(target);
                }
            }
        }
    }
}
