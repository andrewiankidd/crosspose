using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>
/// Exposes a published host port on this machine's LAN addresses so other machines can reach a stack service.
/// Podman in WSL publishes to Windows loopback only; a netsh portproxy on each LAN address forwards to it,
/// and an inbound firewall rule admits only the configured source range.
/// Enabled per port with the additional key <c>lan-expose:&lt;port&gt;@&lt;source CIDR&gt;</c>.
/// </summary>
public sealed class LanExposeCheck : ICheckFix
{
    public const string Prefix = "lan-expose:";
    private const string RulePrefix = "crosspose-lan-expose-";
    private readonly int _port;
    private readonly string _allowFrom;

    public LanExposeCheck(int port, string allowFrom)
    {
        if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrWhiteSpace(allowFrom)) throw new ArgumentException("A source range is required.", nameof(allowFrom));
        _port = port;
        _allowFrom = allowFrom.Trim();
    }

    public string Name => $"lan-expose-{_port}";
    public string Description => $"Exposes host port {_port} on this machine's LAN addresses to {_allowFrom} (portproxy to localhost plus a scoped firewall rule).";
    public bool IsAdditional => true;
    public string AdditionalKey => $"{Prefix}{_port}@{_allowFrom}";
    public bool CanFix => true;
    public bool AutoFix => true;
    public int CheckIntervalSeconds => 120;

    /// <summary>Parses <c>lan-expose:&lt;port&gt;@&lt;cidr&gt;</c>; the source range is mandatory so nothing is opened to any source by default.</summary>
    public static bool TryParse(string key, out int port, out string allowFrom)
    {
        port = 0;
        allowFrom = string.Empty;
        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var body = key[Prefix.Length..];
        var at = body.IndexOf('@');
        if (at <= 0 || at == body.Length - 1) return false;
        if (!int.TryParse(body[..at], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port <= 0 || port > 65535) return false;
        allowFrom = body[(at + 1)..].Trim();
        return IsValidSource(allowFrom);
    }

    internal static bool IsValidSource(string source)
    {
        var slash = source.IndexOf('/');
        var address = slash < 0 ? source : source[..slash];
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        return slash < 0 || (int.TryParse(source[(slash + 1)..], out var bits) && bits is >= 0 and <= 32);
    }

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var addresses = LanAddresses();
        if (addresses.Count == 0)
            return CheckResult.Failure("No LAN IPv4 address found to expose the port on.");

        var proxies = await runner.RunAsync("netsh", "interface portproxy show v4tov4", cancellationToken: cancellationToken);
        var rules = await runner.RunAsync("netsh", "advfirewall firewall show rule name=all dir=in", cancellationToken: cancellationToken);
        var missing = addresses
            .Where(a => !HasProxy(proxies.StandardOutput, a, _port) || rules.StandardOutput.IndexOf(RuleName(a), StringComparison.OrdinalIgnoreCase) < 0)
            .ToList();

        return missing.Count == 0
            ? CheckResult.Success($"Port {_port} is exposed on {string.Join(", ", addresses)} to {_allowFrom}.")
            : CheckResult.Failure($"Port {_port} is not exposed on {string.Join(", ", missing)}.");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var addresses = LanAddresses();
        if (addresses.Count == 0)
            return FixResult.Failure("No LAN IPv4 address found to expose the port on.");

        foreach (var address in addresses)
        {
            var add = await runner.RunElevatedAsync("netsh",
                $"interface portproxy add v4tov4 listenaddress={address} listenport={_port} connectaddress=127.0.0.1 connectport={_port}",
                cancellationToken);
            if (!add.IsSuccess)
            {
                logger.LogWarning("event=doctor.lan_expose.portproxy_failed port={Port} address={Address} error={Error}", _port, address, (add.StandardError + add.StandardOutput).Trim());
                return FixResult.Failure($"Could not add the port proxy for {address}:{_port}.");
            }

            // Delete then add, so a changed source range replaces the old rule.
            await runner.RunElevatedAsync("netsh", $"advfirewall firewall delete rule name=\"{RuleName(address)}\"", cancellationToken);
            var rule = await runner.RunElevatedAsync("netsh",
                $"advfirewall firewall add rule name=\"{RuleName(address)}\" dir=in action=allow protocol=TCP localip={address} localport={_port} remoteip={_allowFrom}",
                cancellationToken);
            if (!rule.IsSuccess)
            {
                logger.LogWarning("event=doctor.lan_expose.firewall_failed port={Port} address={Address} error={Error}", _port, address, (rule.StandardError + rule.StandardOutput).Trim());
                return FixResult.Failure($"Could not add the firewall rule for {address}:{_port}.");
            }
        }

        return FixResult.Success($"Exposed port {_port} on {string.Join(", ", addresses)} to {_allowFrom}.");
    }

    private string RuleName(string address) => $"{RulePrefix}{_port}-{address.Replace('.', '-')}";

    private static bool HasProxy(string output, string address, int port) =>
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
              .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
              .Any(t => t.Length >= 4 && t[0] == address && t[1] == port.ToString(CultureInfo.InvariantCulture));

    // Physical LAN adapters only: virtual switches (Hyper-V, WSL, Docker) are not where other machines connect.
    private static List<string> LanAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet
                && !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                && !n.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
            .Select(a => a.Address.ToString())
            .Distinct()
            .ToList();
}
