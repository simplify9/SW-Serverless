using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SW.Serverless.Runtimes
{
    /// <summary>
    /// Cuts the environment a process is about to be started with down to what it needs to run.
    /// </summary>
    /// <remarks>
    /// A child process is given a copy of its parent's whole environment unless told otherwise, and
    /// a host's environment is where its own settings live. An adapter is someone else's code: it
    /// is given its values by the host, on purpose, and has no call on the rest. What stays is what
    /// a runtime needs to find itself, its libraries, a temp folder, the locale and time zone, the
    /// certificates and proxy outbound calls go through, and the settings the launchers here set.
    /// </remarks>
    public static class AdapterEnvironment
    {
        /// <summary>Passed by exact name.</summary>
        static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
        {
            // Finding programs, libraries and a place to write.
            "PATH", "HOME", "USER", "LOGNAME", "SHELL", "HOSTNAME", "TMPDIR", "TEMP", "TMP",
            "LD_LIBRARY_PATH", "DYLD_LIBRARY_PATH",
            // Locale and time.
            "LANG", "LANGUAGE", "TZ", "TZDIR",
            // Outbound calls: the certificates to trust and the proxy to go through.
            "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE",
            "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY",
            // The runtimes' own.
            "PYTHONUNBUFFERED", "PYTHONDONTWRITEBYTECODE", "PYTHONHOME", "PYTHONIOENCODING", "VIRTUAL_ENV",
            // Windows: a process there doesn't start, or can't resolve names or load libraries, without these.
            "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATHEXT", "OS",
            "USERNAME", "USERDOMAIN", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "COMPUTERNAME",
            "APPDATA", "LOCALAPPDATA", "ProgramData", "ALLUSERSPROFILE", "PUBLIC",
            "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
            "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
            "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION",
        };

        /// <summary>Passed when the name starts with one of these.</summary>
        static readonly string[] Prefixes =
        {
            // Locale categories.
            "LC_",
            // How the .NET runtime is found and tuned: DOTNET_ROOT, DOTNET_ROLL_FORWARD, the GC
            // settings the launchers set. COMPlus_ is the older spelling of the same.
            "DOTNET_", "COMPlus_",
            // Set by this library for the adapter it starts.
            "SW_SERVERLESS_",
        };

        /// <summary>Whether a variable of this name is passed, given what the host added.</summary>
        public static bool Passes(string name, IEnumerable<string> allow = null)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (Names.Contains(name)) return true;
            if (Prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return true;
            if (allow == null) return false;

            foreach (var entry in allow)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var pattern = entry.Trim();
                if (pattern.EndsWith('*')
                        ? name.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
                        : string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Removes from <paramref name="startInfo"/> every variable that isn't passed. Call it last,
        /// after anything the launch sets itself.
        /// </summary>
        public static ProcessStartInfo Minimal(ProcessStartInfo startInfo, IEnumerable<string> allow = null)
        {
            // Reading Environment fills it with this process's own, which is what gets cut down.
            foreach (var name in startInfo.Environment.Keys.ToArray())
                if (!Passes(name, allow))
                    startInfo.Environment.Remove(name);
            return startInfo;
        }

        /// <summary>Applies <paramref name="options"/>: nothing under Inherit, <see cref="Minimal"/> otherwise.</summary>
        public static ProcessStartInfo Apply(ProcessStartInfo startInfo, AdapterRuntimeOptions options) =>
            options is { Environment: AdapterEnvironmentMode.Minimal }
                ? Minimal(startInfo, options.EnvironmentAllow)
                : startInfo;
    }
}
