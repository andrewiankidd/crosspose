namespace Crosspose.Core.Orchestration;

public static class ImageNames
{
    /// <summary>The image's own name and tag without its registry and repository path, for narrow columns.</summary>
    public static string Short(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return string.Empty;
        var trimmed = image.Trim();
        var at = trimmed.IndexOf('@');
        var digest = at >= 0 ? trimmed[(at + 1)..] : null;
        var reference = at >= 0 ? trimmed[..at] : trimmed;
        var name = reference[(reference.LastIndexOf('/') + 1)..];
        if (digest is null) return name;
        var hash = digest[(digest.IndexOf(':') + 1)..];
        return $"{name}@{hash[..Math.Min(12, hash.Length)]}";
    }
}
