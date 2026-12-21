using System;
using System.IO;
using System.ServiceProcess;
using System.Text;
using System.Runtime.InteropServices;

namespace eGPUManager
{
    internal sealed class GpuManagerService : ServiceBase
    {
        private readonly HeadlessManager manager;

        public GpuManagerService(string? pciId, bool enableMode)
        {
            ServiceName = "eGPUManager";
            CanStop = true;
            CanPauseAndContinue = false;
            AutoLog = false;
            // A service does not get SystemEvents like the tray app: ask the SCM for
            // session (lock/unlock) and power (suspend/resume) notifications instead.
            CanHandleSessionChangeEvent = enableMode;
            CanHandlePowerEvent = enableMode;
            manager = new HeadlessManager(pciId, enableMode);
        }

        protected override void OnStart(string[] args)
        {
            manager.Start();
            base.OnStart(args);
        }

        protected override void OnStop()
        {
            manager.Stop();
            base.OnStop();
        }

        protected override void OnSessionChange(SessionChangeDescription changeDescription)
        {
            switch (changeDescription.Reason)
            {
                case SessionChangeReason.SessionLock:
                    manager.OnSystemInactive($"Session {changeDescription.SessionId} locked");
                    break;
                case SessionChangeReason.SessionUnlock:
                    manager.OnSystemActive($"Session {changeDescription.SessionId} unlocked", 3000);
                    break;
                case SessionChangeReason.ConsoleConnect:
                    // Fast user switching: another user took the console without an unlock.
                    manager.OnSystemActive($"Session {changeDescription.SessionId} connected to console", 3000);
                    break;
            }
            base.OnSessionChange(changeDescription);
        }

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            switch (powerStatus)
            {
                case PowerBroadcastStatus.Suspend:
                    // Runs synchronously so the eGPU is disabled before the system sleeps.
                    manager.OnSystemInactive("System is suspending");
                    break;
                case PowerBroadcastStatus.ResumeSuspend:
                case PowerBroadcastStatus.ResumeAutomatic:
                    manager.OnSystemActive($"System is resuming ({powerStatus})", 5000);
                    break;
            }
            return true;
        }
    }

    internal sealed class HeadlessManager
    {
        private readonly string? initialPciId;
        private readonly bool enableMode;
        private readonly System.Timers.Timer autoscanTimer;
        private readonly System.Timers.Timer reconnectTimer;
        private bool isAutoscanMode;
        private volatile string? currentInstanceId;
        private readonly string logFilePath;
        private readonly object logLock = new();
        private readonly object deviceLock = new();

        // True while the session is locked or the system is suspending: the eGPU is
        // intentionally disabled and must not be re-enabled by the reconnect check.
        private volatile bool systemInactive;
        private DateTime lastReenableAttempt = DateTime.MinValue;
        private int reenableInProgress;
        private int resumeGeneration;

        public HeadlessManager(string? pciId, bool enableMode)
        {
            initialPciId = pciId;
            this.enableMode = enableMode;
            autoscanTimer = new System.Timers.Timer(5000);
            autoscanTimer.Elapsed += AutoscanTimer_Elapsed;
            autoscanTimer.AutoReset = true;
            reconnectTimer = new System.Timers.Timer(5000);
            reconnectTimer.Elapsed += (s, e) => CheckReconnectedDisabledDevice();
            reconnectTimer.AutoReset = true;
            logFilePath = InitializeLogFile();
        }

        public void Start()
        {
            Log("Service mode starting...");

            if (!string.IsNullOrWhiteSpace(initialPciId))
            {
                currentInstanceId = initialPciId;
                Properties.Settings.Default.DeviceInstanceId = currentInstanceId;
                Properties.Settings.Default.Save();
                Log($"Using provided PCI ID: {currentInstanceId}");
                if (enableMode)
                {
                    TryEnableDevice(currentInstanceId);
                }
                isAutoscanMode = false;
            }
            else
            {
                isAutoscanMode = true;
                Log("Autoscan mode enabled for service.");
                string savedId = Properties.Settings.Default.DeviceInstanceId;
                if (!string.IsNullOrWhiteSpace(savedId))
                {
                    currentInstanceId = savedId;
                    Log($"Loaded saved InstanceId: {savedId}");
                    if (enableMode)
                    {
                        TryEnableDevice(savedId);
                    }
                }
                else
                {
                    string? detectedId = EgpuDetector.Detect(Log);
                    if (!string.IsNullOrEmpty(detectedId))
                    {
                        currentInstanceId = detectedId;
                        Properties.Settings.Default.DeviceInstanceId = detectedId;
                        Properties.Settings.Default.Save();
                        Log($"Detected eGPU InstanceId: {detectedId}");
                        if (enableMode)
                        {
                            TryEnableDevice(detectedId);
                        }
                    }
                    else
                    {
                        Log("No eGPU device detected at service start.");
                    }
                }

                autoscanTimer.Start();
                Log("Autoscan timer started.");
            }

            if (enableMode)
            {
                reconnectTimer.Start();
                Log("Management ENABLED: handling session lock/unlock, suspend/resume and eGPU reconnection.");
            }
            else
            {
                Log("Management DISABLED (service started without --enable): the eGPU is only detected, never enabled or disabled.");
            }
        }

        public void Stop()
        {
            autoscanTimer.Stop();
            reconnectTimer.Stop();
            Log("Service mode stopped.");
        }

        /// <summary>Session locked or system suspending: disable the eGPU (only if it is connected).</summary>
        public void OnSystemInactive(string reason)
        {
            if (!enableMode)
                return;

            systemInactive = true;
            Interlocked.Increment(ref resumeGeneration); // cancel any pending re-enable
            string? id = currentInstanceId;
            Log($"EVENT: {reason}. Disabling eGPU...");
            if (string.IsNullOrWhiteSpace(id))
            {
                Log("No eGPU InstanceId configured. Nothing to disable.");
                return;
            }
            SetDeviceState(id, false);
        }

        /// <summary>Session unlocked or system resumed: re-enable the eGPU after a delay, with retries.</summary>
        public void OnSystemActive(string reason, int initialDelayMs)
        {
            if (!enableMode)
                return;

            // Resume raises both ResumeAutomatic and ResumeSuspend, and an unlock usually
            // follows a resume: only the first event after an inactive period acts.
            if (!systemInactive)
            {
                Log($"EVENT: {reason}. eGPU already managed as active, nothing to do.");
                return;
            }

            systemInactive = false;
            int generation = Interlocked.Increment(ref resumeGeneration);
            string? id = currentInstanceId;
            Log($"EVENT: {reason}. Enabling eGPU...");
            if (string.IsNullOrWhiteSpace(id))
            {
                Log("No eGPU InstanceId configured. Nothing to enable.");
                return;
            }

            // Never block the SCM handler thread: wait and retry in the background.
            Task.Run(async () =>
            {
                await Task.Delay(initialDelayMs);
                await AttemptEnableWithRetry(id, generation);
            });
        }

        private async Task AttemptEnableWithRetry(string instanceId, int generation)
        {
            int maxRetries = Properties.Settings.Default.RetryCount > 0 ? Properties.Settings.Default.RetryCount : 6;
            int initialBackoffMs = Properties.Settings.Default.InitialBackoffMs > 0 ? Properties.Settings.Default.InitialBackoffMs : 1000;
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                // A lock/suspend that arrived meanwhile wins over this pending enable.
                if (generation != Volatile.Read(ref resumeGeneration))
                {
                    Log("Pending eGPU enable cancelled by a newer lock/suspend event.");
                    return;
                }

                if (EgpuDetector.IsPresent(instanceId))
                {
                    Log($"Device found before attempt #{attempt + 1}. Enabling {instanceId}...");
                    SetDeviceState(instanceId, true);
                    return;
                }

                int delayMs = initialBackoffMs * (int)Math.Pow(2, attempt);
                Log($"Retry #{attempt + 1}: device not found yet. Waiting {delayMs}ms before next attempt...");
                await Task.Delay(delayMs);
            }

            Log($"ERROR: configured device '{instanceId}' not found after retries. Will not enable.");
        }

        /// <summary>The eGPU was plugged back in while disabled: enable it (at most once a minute).</summary>
        private void CheckReconnectedDisabledDevice()
        {
            if (systemInactive)
                return;

            string? id = currentInstanceId;
            if (string.IsNullOrWhiteSpace(id))
                return;

            try
            {
                if (!EgpuDetector.IsPresentAndDisabled(id))
                    return;

                if (DateTime.UtcNow - lastReenableAttempt < TimeSpan.FromMinutes(1))
                    return;

                if (Interlocked.Exchange(ref reenableInProgress, 1) == 1)
                    return;

                try
                {
                    lastReenableAttempt = DateTime.UtcNow;
                    Log($"eGPU {id} is connected but disabled. Re-enabling...");
                    SetDeviceState(id, true);
                }
                finally
                {
                    Interlocked.Exchange(ref reenableInProgress, 0);
                }
            }
            catch (Exception ex)
            {
                Log($"Reconnect check error: {ex.Message}");
            }
        }

        private void AutoscanTimer_Elapsed(object? sender, System.Timers.ElapsedEventArgs e)
        {
            if (!isAutoscanMode)
                return;

            // Never overwrite an InstanceId that is already configured.
            if (!string.IsNullOrWhiteSpace(currentInstanceId))
                return;

            try
            {
                string? detectedId = EgpuDetector.Detect();
                if (!string.IsNullOrEmpty(detectedId))
                {
                    currentInstanceId = detectedId;
                    Properties.Settings.Default.DeviceInstanceId = detectedId;
                    Properties.Settings.Default.Save();
                    Log($"Autoscan detected eGPU InstanceId: {detectedId}");
                    if (enableMode)
                    {
                        TryEnableDevice(detectedId);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Autoscan error: {ex.Message}");
            }
        }

        private void TryEnableDevice(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
                return;

            bool success = SetDeviceState(instanceId, true);
            if (success)
            {
                Log("Device enable request completed successfully.");
            }
            else
            {
                Log("Device enable request failed.");
            }
        }

        private string InitializeLogFile()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "eGPUManager", "logs");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"eGPUManager_service_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Service log started{Environment.NewLine}");
            return path;
        }

        private void Log(string message)
        {
            string logEntry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
            try
            {
                // Timers, SCM events and background retries may log at the same time.
                lock (logLock)
                {
                    File.AppendAllText(logFilePath, logEntry);
                }
            }
            catch { }
        }

        private bool SetDeviceState(string instanceId, bool enable)
        {
            // Lock events, resume retries and the reconnect timer can race on the device.
            lock (deviceLock)
            {
                return SetDeviceStateCore(instanceId, enable);
            }
        }

        private bool SetDeviceStateCore(string instanceId, bool enable)
        {
            IntPtr hDevInfo = (IntPtr)INVALID_HANDLE_VALUE;
            try
            {
                if (!enable && !EgpuDetector.IsPresent(instanceId))
                {
                    Log($"Device {instanceId} is not connected. Disable skipped.");
                    return false;
                }

                Log($"Attempting to {(enable ? "enable" : "disable")} device: {instanceId}");
                Guid guid = Guid.Empty;
                hDevInfo = SetupDiGetClassDevs(ref guid, instanceId, IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_DEVICEINTERFACE);
                if (hDevInfo == (IntPtr)INVALID_HANDLE_VALUE)
                {
                    int err = Marshal.GetLastWin32Error();
                    Log($"ERROR: SetupDiGetClassDevs failed. Win32Error={err}");
                    return false;
                }

                SP_DEVINFO_DATA devInfoData = new SP_DEVINFO_DATA();
                devInfoData.cbSize = (uint)Marshal.SizeOf(devInfoData);

                if (!SetupDiEnumDeviceInfo(hDevInfo, 0, ref devInfoData))
                {
                    int err = Marshal.GetLastWin32Error();
                    Log($"ERROR: SetupDiEnumDeviceInfo failed. Win32Error={err}");
                    return false;
                }

                SP_PROPCHANGE_PARAMS propChangeParams = new SP_PROPCHANGE_PARAMS();
                propChangeParams.ClassInstallHeader.cbSize = (uint)Marshal.SizeOf(typeof(SP_CLASSINSTALL_HEADER));
                propChangeParams.ClassInstallHeader.InstallFunction = DIF_PROPERTYCHANGE;
                propChangeParams.StateChange = enable ? DICS_ENABLE : DICS_DISABLE;
                propChangeParams.Scope = DICS_FLAG_GLOBAL;
                propChangeParams.HwProfile = 0;

                if (!SetupDiSetClassInstallParams(hDevInfo, ref devInfoData, ref propChangeParams, (uint)Marshal.SizeOf(propChangeParams)))
                {
                    int err = Marshal.GetLastWin32Error();
                    Log($"ERROR: SetupDiSetClassInstallParams failed. Win32Error={err}");
                    return false;
                }

                bool called = SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, hDevInfo, ref devInfoData);
                if (!called)
                {
                    int err = Marshal.GetLastWin32Error();
                    Log($"ERROR: SetupDiCallClassInstaller failed. Win32Error={err}");
                    return false;
                }

                Log($"SUCCESS: Device has been {(enable ? "enabled" : "disabled")}. ");
                return true;
            }
            catch (Exception ex)
            {
                Log($"ERROR while changing device state: {ex.Message}");
                return false;
            }
            finally
            {
                if (hDevInfo != (IntPtr)INVALID_HANDLE_VALUE)
                    SetupDiDestroyDeviceInfoList(hDevInfo);
            }
        }

        const int INVALID_HANDLE_VALUE = -1;
        const uint DIGCF_ALLCLASSES = 0x00000004;
        const uint DIGCF_PRESENT = 0x00000002;
        const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        const uint SPDRP_HARDWAREID = 0x00000001;
        const uint DIF_PROPERTYCHANGE = 0x00000012;
        const uint DICS_ENABLE = 0x00000001;
        const uint DICS_DISABLE = 0x00000002;
        const uint DICS_FLAG_GLOBAL = 0x00000001;

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_CLASSINSTALL_HEADER
        {
            public uint cbSize;
            public uint InstallFunction;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_PROPCHANGE_PARAMS
        {
            public SP_CLASSINSTALL_HEADER ClassInstallHeader;
            public uint StateChange;
            public uint Scope;
            public uint HwProfile;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex, ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool SetupDiGetDeviceRegistryProperty(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, uint Property, out uint PropertyRegDataType, byte[]? PropertyBuffer, uint PropertyBufferSize, out uint RequiredSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool SetupDiGetDeviceInstanceId(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, StringBuilder DeviceInstanceId, uint DeviceInstanceIdSize, out uint RequiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiSetClassInstallParams(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, ref SP_PROPCHANGE_PARAMS ClassInstallParams, uint ClassInstallParamsSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiCallClassInstaller(uint InstallFunction, IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData);
    }
}
