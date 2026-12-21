using System.Reflection;

namespace eGPUManager
{
    internal static class AppInfo
    {
        /// <summary>
        /// Application version, taken from the assembly informational version (csproj &lt;Version&gt;).
        /// </summary>
        public static string Version { get; } = GetVersion();

        private static string GetVersion()
        {
            var assembly = Assembly.GetExecutingAssembly();
            string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                // Strip source revision metadata (e.g. "26.5.1+abcdef")
                int plus = informational.IndexOf('+');
                return plus >= 0 ? informational[..plus] : informational;
            }

            return assembly.GetName().Version?.ToString(3) ?? "unknown";
        }
    }
}
