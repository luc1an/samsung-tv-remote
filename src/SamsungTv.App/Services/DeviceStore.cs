using Microsoft.Maui.Storage;

namespace SamsungTv.App.Services;

/// <summary>
/// Remembers the TV between launches: its address, a friendly name, its MAC for Wake-on-LAN,
/// and the pairing token issued by the secure remote-control channel.
///
/// The token goes to <see cref="SecureStorage"/> (keystore-backed) and everything else to
/// <see cref="Preferences"/>. SecureStorage throws on a handful of devices with a broken
/// keystore, so every call falls back to Preferences rather than bringing the app down —
/// losing the token only costs the user one on-screen approval.
/// </summary>
public sealed class DeviceStore
{
    private const string HostKey = "tv.host";
    private const string NameKey = "tv.name";
    private const string MacKey = "tv.mac";
    private const string TokenKey = "tv.token";

    public string? Host
    {
        get => NullIfBlank(Preferences.Default.Get(HostKey, ""));
        set => Preferences.Default.Set(HostKey, value ?? "");
    }

    public string? Name
    {
        get => NullIfBlank(Preferences.Default.Get(NameKey, ""));
        set => Preferences.Default.Set(NameKey, value ?? "");
    }

    /// <summary>Wi-Fi MAC as reported by /api/v2/, kept so the TV can be woken when it is off.</summary>
    public string? MacAddress
    {
        get => NullIfBlank(Preferences.Default.Get(MacKey, ""));
        set => Preferences.Default.Set(MacKey, value ?? "");
    }

    public async Task<string?> GetTokenAsync()
    {
        try
        {
            var token = await SecureStorage.Default.GetAsync(TokenKey).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
                return token;
        }
        catch (Exception)
        {
            // Keystore unavailable — fall through to the plain preference.
        }

        return NullIfBlank(Preferences.Default.Get(TokenKey, ""));
    }

    public async Task SetTokenAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            SecureStorage.Default.Remove(TokenKey);
            Preferences.Default.Remove(TokenKey);
            return;
        }

        try
        {
            await SecureStorage.Default.SetAsync(TokenKey, token).ConfigureAwait(false);
            Preferences.Default.Remove(TokenKey);
        }
        catch (Exception)
        {
            Preferences.Default.Set(TokenKey, token);
        }
    }

    /// <summary>Forgets the TV entirely, token included — the "pair with a different set" path.</summary>
    public async Task ClearAsync()
    {
        Preferences.Default.Remove(HostKey);
        Preferences.Default.Remove(NameKey);
        Preferences.Default.Remove(MacKey);
        await SetTokenAsync(null).ConfigureAwait(false);
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
