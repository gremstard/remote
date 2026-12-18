using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace WebRemote.WinApp;

public sealed record HotspotStatus(bool Available, bool On, string? Ssid, string? Passphrase, int Clients, string? Message);

/// <summary>Windows Mobile Hotspot through WinRT NetworkOperatorTetheringManager (no admin needed).
/// Windows needs a connection profile to "share"; we prefer the internet profile and fall back to any
/// connected adapter (e.g. Ethernet without internet) so the hotspot can run as a plain local Wi-Fi.</summary>
static class Hotspot
{
    static NetworkOperatorTetheringManager GetManager()
    {
        var profile = NetworkInformation.GetInternetConnectionProfile();
        string? lastReason = null;
        if (profile != null)
        {
            var cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
            if (cap == TetheringCapability.Enabled) return NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            lastReason = Explain(cap);
        }
        foreach (var p in NetworkInformation.GetConnectionProfiles())
        {
            try
            {
                if (p.NetworkAdapter == null) continue;
                if (NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(p) == TetheringCapability.Enabled)
                    return NetworkOperatorTetheringManager.CreateFromConnectionProfile(p);
            }
            catch { }
        }
        throw new InvalidOperationException(lastReason ??
            "No network connection that Windows can share. The Mobile Hotspot needs this PC to be connected to some network " +
            "(Wi-Fi or Ethernet) first. Alternatively put the Mac on the same Wi-Fi as this PC.");
    }

    static string Explain(TetheringCapability c) => c switch
    {
        TetheringCapability.DisabledByGroupPolicy => "Mobile Hotspot is disabled by group policy (company/school PC).",
        TetheringCapability.DisabledByHardwareLimitation => "This PC's Wi-Fi adapter does not support hosting a hotspot.",
        TetheringCapability.DisabledByOperator => "Hotspot disabled by the mobile operator.",
        TetheringCapability.DisabledBySku => "Hotspot not supported by this Windows edition.",
        TetheringCapability.DisabledByRequiredAppNotInstalled => "A required app is not installed.",
        TetheringCapability.DisabledDueToUnknownCause => "Hotspot unavailable (unknown cause). Is Wi-Fi turned on?",
        TetheringCapability.DisabledBySystemCapability => "Hotspot disabled by a system capability.",
        _ => "Hotspot unavailable: " + c,
    };

    public static HotspotStatus GetStatus()
    {
        try
        {
            var m = GetManager();
            var cfg = m.GetCurrentAccessPointConfiguration();
            bool on = m.TetheringOperationalState == TetheringOperationalState.On;
            return new HotspotStatus(true, on, cfg.Ssid, cfg.Passphrase, on ? (int)m.ClientCount : 0,
                m.TetheringOperationalState == TetheringOperationalState.InTransition ? "Switching…" : null);
        }
        catch (Exception ex) { return new HotspotStatus(false, false, null, null, 0, ex.Message); }
    }

    public static async Task<string?> ConfigureAsync(string ssid, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(ssid) || ssid.Length > 32) return "Network name must be 1–32 characters.";
        if (passphrase.Length < 8 || passphrase.Length > 63) return "Password must be 8–63 characters.";
        try
        {
            var m = GetManager();
            var cfg = m.GetCurrentAccessPointConfiguration();
            cfg.Ssid = ssid; cfg.Passphrase = passphrase;
            await m.ConfigureAccessPointAsync(cfg);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <returns>null on success, otherwise an error message.</returns>
    public static async Task<string?> StartAsync()
    {
        try
        {
            var m = GetManager();
            if (m.TetheringOperationalState == TetheringOperationalState.On) return null;
            var r = await m.StartTetheringAsync();
            if (r.Status == TetheringOperationStatus.Success) return null;
            return $"Could not start hotspot: {r.Status}" + (string.IsNullOrEmpty(r.AdditionalErrorMessage) ? "" : $" ({r.AdditionalErrorMessage})") +
                   (r.Status == TetheringOperationStatus.WiFiDeviceOff ? " — turn Wi-Fi on." : "");
        }
        catch (Exception ex) { return ex.Message; }
    }

    public static async Task<string?> StopAsync()
    {
        try
        {
            var m = GetManager();
            if (m.TetheringOperationalState == TetheringOperationalState.Off) return null;
            var r = await m.StopTetheringAsync();
            return r.Status == TetheringOperationStatus.Success ? null : $"Could not stop hotspot: {r.Status} {r.AdditionalErrorMessage}";
        }
        catch (Exception ex) { return ex.Message; }
    }
}
