using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;

namespace Crosspose.Core.Kubernetes;

/// <summary>
/// The local cluster a Kubernetes bundle runs on: minikube on the podman driver inside the crosspose distro, with
/// minikube, kubectl and helm installed there from their official release URLs.
/// </summary>
public static class KubernetesTarget
{
    public const string Profile = "crosspose";
    public const string RegistrySecret = "crosspose-registry";

    /// <summary>Runs a POSIX script as root in the crosspose distro; minikube's podman driver needs root.</summary>
    public static Task<ProcessResult> RunAsync(ProcessRunner runner, string script, CancellationToken cancellationToken = default) =>
        runner.RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -u root -e sh -s", stdin: script.Replace("\r\n", "\n"), cancellationToken: cancellationToken);

    /// <summary>Prints one line per tool: "&lt;tool&gt; ok &lt;version&gt;" or "&lt;tool&gt; missing".</summary>
    public const string ToolsProbeScript = """
        export PATH="/usr/local/bin:$PATH"
        if minikube version --short >/dev/null 2>&1; then echo "minikube ok $(minikube version --short)"; else echo "minikube missing"; fi
        if kubectl version --client 2>/dev/null | grep -q 'Client Version'; then echo "kubectl ok $(kubectl version --client 2>/dev/null | head -1 | sed 's/Client Version: //')"; else echo "kubectl missing"; fi
        if helm version --short >/dev/null 2>&1; then echo "helm ok $(helm version --short)"; else echo "helm missing"; fi
        """;

    /// <summary>
    /// Installs what <see cref="ToolsProbeScript"/> reports missing, from each project's release URL with its published checksum.
    /// minikube is linked against glibc, so on Alpine it needs gcompat.
    /// </summary>
    public const string ToolsInstallScript = """
        set -e
        export PATH="/usr/local/bin:$PATH"
        if command -v apk >/dev/null; then apk add --no-cache curl gcompat >/dev/null; fi
        ARCH=$(uname -m); case "$ARCH" in x86_64) ARCH=amd64 ;; aarch64) ARCH=arm64 ;; esac
        TMP=$(mktemp -d); cd "$TMP"
        get() { curl -fsSL --retry 3 -o "$1" "$2"; }
        if ! minikube version --short >/dev/null 2>&1; then
          get minikube "https://storage.googleapis.com/minikube/releases/latest/minikube-linux-$ARCH"
          echo "$(curl -fsSL "https://storage.googleapis.com/minikube/releases/latest/minikube-linux-$ARCH.sha256")  minikube" | sha256sum -c -
          install -m 0755 minikube /usr/local/bin/minikube
        fi
        if ! kubectl version --client >/dev/null 2>&1; then
          KV=$(curl -fsSL https://dl.k8s.io/release/stable.txt)
          get kubectl "https://dl.k8s.io/release/$KV/bin/linux/$ARCH/kubectl"
          echo "$(curl -fsSL "https://dl.k8s.io/release/$KV/bin/linux/$ARCH/kubectl.sha256")  kubectl" | sha256sum -c -
          install -m 0755 kubectl /usr/local/bin/kubectl
        fi
        if ! helm version --short >/dev/null 2>&1; then
          HV=$(curl -fsSL https://get.helm.sh/helm-latest-version)
          get helm.tgz "https://get.helm.sh/helm-$HV-linux-$ARCH.tar.gz"
          echo "$(curl -fsSL "https://get.helm.sh/helm-$HV-linux-$ARCH.tar.gz.sha256sum" | cut -d' ' -f1)  helm.tgz" | sha256sum -c -
          tar -xzf helm.tgz "linux-$ARCH/helm"
          install -m 0755 "linux-$ARCH/helm" /usr/local/bin/helm
        fi
        cd / && rm -rf "$TMP"
        """;

    /// <summary>Prints the cluster's host state ("Running", "Stopped", or "Nonexistent").</summary>
    public const string StatusScript = $$$"""
        export PATH="/usr/local/bin:$PATH"
        S=$(minikube status -p {{{Profile}}} --format '{{.Host}}' 2>/dev/null | head -1)
        echo "${S:-Nonexistent}"
        """;

    /// <summary>Starts (or creates) the cluster with every CPU and 70% of the distro's memory; WSL's own memory limit caps the distro.</summary>
    public const string StartScript = $$"""
        set -e
        export PATH="/usr/local/bin:$PATH"
        MEM=$(awk '/MemTotal/ { printf "%d", $2 * 0.7 / 1024 }' /proc/meminfo)
        minikube start -p {{Profile}} --driver=podman --container-runtime=containerd --cpus=max --memory="$MEM" --force --wait=apiserver
        minikube update-context -p {{Profile}} >/dev/null
        kubectl config use-context {{Profile}} >/dev/null
        """;

    // Podman caps the node at 2048 pids and the node's systemd gives each container 15% of that (307): too few for mono or sqlservr.
    public const string NodeLimitsScript = $$$"""
        set -e
        export PATH="/usr/local/bin:$PATH"
        if [ "$(podman inspect {{{Profile}}} --format '{{.HostConfig.PidsLimit}}')" != "-1" ]; then
          podman update --pids-limit=-1 {{{Profile}}} >/dev/null
          echo "Lifted the pids limit of the minikube node {{{Profile}}}"
        fi
        if ! podman exec {{{Profile}}} test -f /etc/systemd/system.conf.d/crosspose-tasks.conf; then
          podman exec {{{Profile}}} sh -c 'mkdir -p /etc/systemd/system.conf.d && printf "[Manager]\nDefaultTasksMax=infinity\n" > /etc/systemd/system.conf.d/crosspose-tasks.conf && systemctl daemon-reexec'
          echo "Set DefaultTasksMax=infinity in the minikube node {{{Profile}}}"
        fi
        """;

    public const string UrlRewritePlugin = "crosspose-url-rewrite";

    // Helm 4 takes a post-renderer only as a plugin; this one replaces literal prefixes listed tab-separated in the file it is given.
    // A third column limits a rewrite to the value: lines of those env names, and an emptied value becomes "".
    public const string UrlRewritePluginScript = $$$"""
        D=/usr/local/share/crosspose/{{{UrlRewritePlugin}}}
        mkdir -p "$D"
        cat > "$D/plugin.yaml" <<'CROSSPOSE_PLUGIN'
        apiVersion: v1
        name: {{{UrlRewritePlugin}}}
        type: postrenderer/v1
        runtime: subprocess
        version: 0.1.0
        runtimeConfig:
          platformCommand:
          - command: ${HELM_PLUGIN_DIR}/rewrite.sh
        CROSSPOSE_PLUGIN
        cat > "$D/rewrite.sh" <<'CROSSPOSE_PLUGIN'
        #!/bin/sh
        exec awk -v pairs="$1" 'BEGIN { while ((getline l < pairs) > 0) { t = index(l, "\t"); if (t > 1) { n++; f[n] = substr(l, 1, t - 1); r[n] = substr(l, t + 1); e[n] = ""; u = index(r[n], "\t"); if (u > 0) { e[n] = "," substr(r[n], u + 1) ","; r[n] = substr(r[n], 1, u - 1) } } } }
        { line = $0
          if (line ~ /^[ \t]*(- )?name:[ \t]*/) { nm = line; sub(/^[ \t]*(- )?name:[ \t]*/, "", nm); gsub(/[" \t]/, "", nm) }
          isval = line ~ /^[ \t]*value:/
          for (i = 1; i <= n; i++) { if (e[i] != "" && !(isval && index(e[i], "," nm ",") > 0)) continue
            out = ""; while ((p = index(line, f[i])) > 0) { out = out substr(line, 1, p - 1) r[i]; line = substr(line, p + length(f[i])) } line = out line
            if (e[i] != "" && line ~ /^[ \t]*value:[ \t]*(#.*)?$/) { sub(/value:[ \t]*/, "value: \"\" ", line); sub(/[ \t]*$/, "", line) } }
          print line }'
        CROSSPOSE_PLUGIN
        chmod +x "$D/rewrite.sh"
        helm plugin list 2>/dev/null | grep -q '^{{{UrlRewritePlugin}}}[[:space:]]' || helm plugin install "$D" >/dev/null
        """;

    public static bool IsRunning(string statusOutput) =>
        statusOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() == "Running";

    public static IReadOnlyDictionary<string, string?> ParseTools(string probeOutput)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in probeOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            result[parts[0]] = parts[1] == "ok" ? (parts.Length > 2 ? parts[2] : string.Empty) : null;
        }
        return result;
    }

    /// <summary>Single-quotes a value for a POSIX shell.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
