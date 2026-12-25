using Android.Content;
using Android.Net.Wifi;

namespace SamsungTv.App;

/// <summary>
/// Holds a Wi-Fi <see cref="WifiManager.MulticastLock"/> for the duration of an SSDP search.
///
/// Android drops inbound multicast and broadcast packets at the Wi-Fi driver to save power.
/// Nothing reports this: the socket binds, the M-SEARCH goes out, and no reply ever arrives.
/// The lock (plus CHANGE_WIFI_MULTICAST_STATE in the manifest) is what lets the replies up
/// to userspace, and it costs real battery — so it is scoped to the search and released.
///
/// Acquiring is best-effort. A device with Wi-Fi off, or an emulator image with no Wi-Fi
/// service, simply yields a lease that holds nothing rather than failing the search: SSDP
/// over Ethernet or on an emulator's NAT interface does not need the lock.
/// </summary>
public sealed class MulticastLease : IDisposable
{
    private WifiManager.MulticastLock? _lock;

    private MulticastLease(WifiManager.MulticastLock? wifiLock) => _lock = wifiLock;

    /// <summary>True when a lock is actually held, i.e. inbound multicast should arrive.</summary>
    public bool IsHeld => _lock?.IsHeld ?? false;

    public static MulticastLease Acquire(string tag = "SamsungAndroidRemote.ssdp")
    {
        try
        {
            var wifi = (WifiManager?)Android.App.Application.Context.GetSystemService(Context.WifiService);
            var wifiLock = wifi?.CreateMulticastLock(tag);
            if (wifiLock is null)
                return new MulticastLease(null);

            // Reference counting off: this lease owns the lock one-for-one, so a leaked
            // lease cannot leave the radio pinned by an unbalanced count.
            wifiLock.SetReferenceCounted(false);
            wifiLock.Acquire();
            return new MulticastLease(wifiLock);
        }
        catch (Exception)
        {
            return new MulticastLease(null);
        }
    }

    public void Dispose()
    {
        var wifiLock = Interlocked.Exchange(ref _lock, null);
        if (wifiLock is null) return;

        try
        {
            if (wifiLock.IsHeld) wifiLock.Release();
        }
        catch (Exception)
        {
            // Releasing a lock the system already tore down is not worth surfacing.
        }

        wifiLock.Dispose();
    }
}
