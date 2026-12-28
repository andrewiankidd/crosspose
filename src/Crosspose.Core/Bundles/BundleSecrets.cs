using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Crosspose.Core.Bundles;

/// <summary>
/// Generates a bundle's secrets once per bundle folder, keeps them in its .crosspose/state, and writes them into a deployment:
/// files at their path under the compose folder, environment values into the deployment's .env (which compose reads).
/// </summary>
public static class BundleSecrets
{
    public static string StateDirectory(BundleManifest m) => Path.Combine(m.Root, ".crosspose", "state");

    /// <summary>Generates whatever is missing and returns every environment value the secrets define.</summary>
    public static IReadOnlyDictionary<string, string> Ensure(BundleManifest m)
    {
        var state = StateDirectory(m);
        Directory.CreateDirectory(Path.Combine(state, "files"));
        var envPath = Path.Combine(state, "env.json");
        var env = File.Exists(envPath)
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(envPath)) ?? new()
            : new Dictionary<string, string>();

        foreach (var s in m.Secrets)
        {
            var kind = s.Generate.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(s.Env) && kind is "password" or "text" && !env.ContainsKey(s.Env!))
            {
                env[s.Env!] = kind == "text" ? s.Value ?? string.Empty : Password(s.Length);
            }
            if (string.IsNullOrWhiteSpace(s.File)) continue;
            var stored = StoredFile(m, s.File!);
            if (File.Exists(stored) || File.Exists(Path.Combine(m.ComposeDirectory, Relative(s.File!)))) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
            switch (kind)
            {
                case "text":
                    File.WriteAllText(stored, s.Value ?? string.Empty, new UTF8Encoding(false));
                    break;
                case "password":
                    File.WriteAllText(stored, Password(s.Length), new UTF8Encoding(false));
                    break;
                case "self-signed-pfx":
                    string? pfxPassword = null;
                    if (!string.IsNullOrWhiteSpace(s.PasswordEnv))
                    {
                        if (!env.TryGetValue(s.PasswordEnv!, out pfxPassword)) env[s.PasswordEnv!] = pfxPassword = Password(24);
                    }
                    File.WriteAllBytes(stored, SelfSignedPfx(s.Subject, pfxPassword));
                    break;
                default:
                    throw new InvalidOperationException($"event=bundle.secret.unknown_generator file={s.File} generate={s.Generate}");
            }
        }

        File.WriteAllText(envPath, JsonSerializer.Serialize(env));
        return env;
    }

    /// <summary>Copies the generated files into <paramref name="deploymentDirectory"/> and writes its .env.</summary>
    public static IReadOnlyDictionary<string, string> WriteTo(BundleManifest m, string deploymentDirectory)
    {
        var env = Ensure(m);
        foreach (var s in m.Secrets.Where(s => !string.IsNullOrWhiteSpace(s.File)))
        {
            var target = Path.Combine(deploymentDirectory, Relative(s.File!));
            var stored = StoredFile(m, s.File!);
            if (File.Exists(target) && !File.Exists(stored)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(stored, target, overwrite: true);
        }
        if (env.Count > 0)
        {
            var lines = env.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={Quote(kv.Value)}");
            File.WriteAllText(Path.Combine(deploymentDirectory, ".env"), string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        }
        return env;
    }

    private static string StoredFile(BundleManifest m, string file) => Path.Combine(StateDirectory(m), "files", Relative(file));

    private static string Relative(string file)
    {
        var p = file.Replace('\\', '/').TrimStart('/');
        if (p.Split('/').Any(seg => seg == "..")) throw new InvalidOperationException($"event=bundle.secret.path_outside file={file}");
        return p.Replace('/', Path.DirectorySeparatorChar);
    }

    private static string Quote(string v) => v.IndexOfAny(new[] { ' ', '#', '"', '\'', '$', '\n' }) >= 0 ? "'" + v.Replace("'", "") + "'" : v;

    /// <summary>At least 20 characters with upper, lower, digit and symbol, so it satisfies SQL Server-style complexity rules.</summary>
    public static string Password(int length)
    {
        const string lower = "abcdefghijkmnopqrstuvwxyz", upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", digits = "23456789", symbols = "_-.";
        length = Math.Max(length, 20);
        var all = lower + upper + digits;
        var chars = new char[length];
        chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];
        for (var i = 4; i < length; i++) chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        return new string(chars.OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).ToArray());
    }

    public static byte[] SelfSignedPfx(string subject, string? password)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        return cert.Export(X509ContentType.Pfx, password);
    }
}
