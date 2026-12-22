namespace Crosspose.Doctor.Core;

/// <summary>
/// Alpine branch the crosspose WSL distro is built from. Podman 6 (Alpine 3.25+) publishes ports
/// through nftables with no listening socket, so WSL localhost forwarding cannot reach Linux containers.
/// </summary>
public static class AlpineRelease
{
    public const string Branch = "v3.23";
    public const int MaxPodmanMajor = 5;
    public const string MirrorBase = "https://dl-cdn.alpinelinux.org/alpine/" + Branch;
}
