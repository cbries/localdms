using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Dms.Core.Security;

/// <summary>
/// Adressen von Reverse Proxys, deren X-Forwarded-*-Header ausgewertet werden. Nur Anfragen aus diesen Netzen dürfen
/// die Client-Adresse (Anmeldesperre, Protokoll) und das Schema überschreiben.
/// </summary>
public sealed record TrustedNetworks(IReadOnlyList<IPNetwork> Networks, IReadOnlyList<string> Invalid)
{
    private static readonly char[] Separators = [',', ';', ' ', '\t', '\r', '\n'];

    /// <summary>Wurde überhaupt etwas angegeben? Auch eine Liste aus lauter ungültigen Einträgen fällt nicht auf den Standard zurück.</summary>
    public bool Configured => Networks.Count > 0 || Invalid.Count > 0;

    /// <summary>Liste aus IP-Adressen und Netzen (CIDR), getrennt durch Komma, Semikolon oder Leerzeichen. „*“ vertraut allen Adressen.</summary>
    public static TrustedNetworks Parse(string? value)
    {
        var networks = new List<IPNetwork>();
        var invalid = new List<string>();
        foreach (var entry in (value ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry == "*")
            {
                networks.Add(new IPNetwork(IPAddress.Any, 0));
                networks.Add(new IPNetwork(IPAddress.IPv6Any, 0));
            }
            else if (TryParseEntry(entry, out var network)) networks.Add(network);
            else invalid.Add(entry);
        }
        return new TrustedNetworks(networks.Distinct().ToList(), invalid);
    }

    /// <summary>Einzelne Adresse („192.168.1.10“, „fd00::1“) oder ein Netz („172.16.0.0/12“).</summary>
    public static bool TryParseEntry(string entry, out IPNetwork network)
    {
        network = default;
        var slash = entry.IndexOf('/');
        var addressText = slash < 0 ? entry : entry[..slash];
        if (!IPAddress.TryParse(addressText, out var address)) return false;
        // IPAddress akzeptiert auch Kurzformen wie „10“ (= 0.0.0.10) – für eine Vertrauensliste zu fehleranfällig.
        if (address.AddressFamily == AddressFamily.InterNetwork && addressText.Count(c => c == '.') != 3) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        var maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = maxPrefix;
        if (slash >= 0 && (!int.TryParse(entry.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix > maxPrefix))
            return false;
        network = Create(address, prefix);
        return true;
    }

    /// <summary>Netz aus Adresse und Präfixlänge; Host-Bits werden entfernt (192.168.1.20/24 → 192.168.1.0/24).</summary>
    public static IPNetwork Create(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bits = Math.Clamp(prefixLength - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bits));
        }
        return new IPNetwork(new IPAddress(bytes), prefixLength);
    }

    /// <summary>
    /// Standard ohne ausdrückliche Liste: Loopback, im Container zusätzlich die Netze der eigenen Schnittstellen. Im
    /// Docker-Bridge-Netz ist das nur das Container-Netz (Proxy-Container im selben Netz, Proxy auf dem Host über das
    /// Gateway) – Clients aus dem Heimnetz behalten durch die Portweiterleitung ihre eigene Adresse und gelten damit nicht
    /// als Proxy. Ohne Container (oder mit Host-Netzwerk) wären die Schnittstellen das Heimnetz selbst, daher nur Loopback.
    /// </summary>
    public static IReadOnlyList<IPNetwork> LocalNetworks(bool includeInterfaces)
    {
        var networks = new List<IPNetwork> { Create(IPAddress.Loopback, 8), Create(IPAddress.IPv6Loopback, 128) };
        if (!includeInterfaces) return networks;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown)) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal) continue;
                    networks.Add(Create(address, unicast.PrefixLength));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Ohne Schnittstelleninformationen bleibt es bei Loopback.
        }
        return networks.Distinct().ToList();
    }
}
