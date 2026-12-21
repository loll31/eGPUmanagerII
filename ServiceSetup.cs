using System.Diagnostics;

namespace eGPUManager
{
    /// <summary>
    /// Builds the sc.exe command that registers the Windows service, shared by the tray
    /// menu and the --install command line option.
    /// </summary>
    internal static class ServiceSetup
    {
        public const string ServiceName = "eGPUManager";
        public const string DisplayName = "eGPU Manager Service";

        /// <summary>
        /// Command line stored in the service's ImagePath. The exe path is quoted so that a
        /// path with spaces starts the right program (and is not an unquoted service path).
        /// --enable: the service manages the eGPU (lock/sleep/reconnect), not just detects it.
        /// </summary>
        public static string BuildBinPath(string exePath) => $"\"{exePath}\" --service --enable";

        /// <summary>
        /// "sc create" with each argument passed separately: .NET then escapes the quotes
        /// inside binPath, which a hand-built argument string lost.
        /// sc.exe expects "binPath=" and its value as two arguments (space after '=').
        /// </summary>
        public static ProcessStartInfo CreateInstallCommand(string exePath)
        {
            var psi = new ProcessStartInfo("sc")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string arg in new[] { "create", ServiceName, "binPath=", BuildBinPath(exePath), "start=", "auto", "DisplayName=", DisplayName })
                psi.ArgumentList.Add(arg);
            return psi;
        }

        /// <summary>Readable form of a command, for logs.</summary>
        public static string Describe(ProcessStartInfo psi) =>
            psi.FileName + " " + string.Join(" ", psi.ArgumentList.Select(a => a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));
    }
}
