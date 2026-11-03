using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace eGPUManager
{
    /// <summary>
    /// Conservative eGPU detection shared by the GUI and the service.
    ///
    /// A display adapter is only considered an eGPU when Windows reports it (or one of its
    /// ancestors in the PnP tree) as removable / outside the local machine container, which is
    /// the case for GPUs attached through a hot-plug PCIe port (Thunderbolt / USB4).
    /// Integrated GPUs and internal dGPUs are never selected. When no adapter qualifies, or when
    /// several do, nothing is returned and the user must enter the InstanceId manually
    /// (this is notably the case for OCuLink docks, which look like internal PCIe devices).
    /// </summary>
    internal static class EgpuDetector
    {
        internal sealed record Candidate(string GpuInstanceId, string? Description, bool IsExternal, string? TargetInstanceId);

        /// <summary>
        /// Returns the InstanceId to manage (the eGPU's parent PCIe bridge when it is also
        /// external, otherwise the eGPU itself), or null when no unambiguous eGPU was found.
        /// </summary>
        public static string? Detect(Action<string>? log = null)
        {
            List<Candidate> candidates;
            try
            {
                candidates = EnumerateCandidates();
            }
            catch (Exception ex)
            {
                log?.Invoke($"Detection error: {ex.Message}");
                return null;
            }

            var external = candidates.FindAll(c => c.IsExternal && c.TargetInstanceId != null);

            if (external.Count == 1)
                return external[0].TargetInstanceId;

            if (log != null)
            {
                if (external.Count > 1)
                    log("Detection: several external GPUs found, none selected automatically. Please enter the InstanceId manually.");
                else
                    log("Detection: no external (hot-plug) GPU found. Internal GPUs are never selected automatically. For OCuLink docks, enter the InstanceId manually.");

                foreach (var c in candidates)
                    log($"  - {(c.IsExternal ? "external" : "internal")}: {c.Description ?? "?"} [{c.GpuInstanceId}]");
            }

            return null;
        }

        /// <summary>
        /// True when the device is currently present (connected). A disconnected device keeps a
        /// "phantom" devnode that CM_LOCATE_DEVNODE_NORMAL does not return.
        /// </summary>
        public static bool IsPresent(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
                return false;
            return CM_Locate_DevNode(out _, instanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS;
        }

        /// <summary>
        /// True when the device is connected but disabled (problem CM_PROB_DISABLED), e.g. an eGPU
        /// that was unplugged while being disabled and plugged back in.
        /// </summary>
        public static bool IsPresentAndDisabled(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId)
                || CM_Locate_DevNode(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                return false;

            return CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) == CR_SUCCESS
                && (status & DN_HAS_PROBLEM) != 0
                && problem == CM_PROB_DISABLED;
        }

        public static List<Candidate> EnumerateCandidates()
        {
            var result = new List<Candidate>();
            Guid displayClass = GUID_DEVCLASS_DISPLAY;
            IntPtr hDevInfo = SetupDiGetClassDevs(ref displayClass, null, IntPtr.Zero, DIGCF_PRESENT);
            if (hDevInfo == INVALID_HANDLE_VALUE)
                return result;

            try
            {
                var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(hDevInfo, i, ref devInfoData); i++)
                {
                    uint devInst = devInfoData.DevInst;
                    string? id = GetDeviceId(devInst);
                    if (id == null || !id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                        continue; // virtual / software display adapters
                    if (id.StartsWith("PCI\\VEN_1414", StringComparison.OrdinalIgnoreCase))
                        continue; // Microsoft Basic Display / Hyper-V

                    bool external = IsExternalChain(devInst);
                    string? target = null;
                    if (external)
                    {
                        // Prefer the parent bridge (as recommended in the README) but only if it is
                        // a PCI device that is itself external: never target a host root port.
                        target = id;
                        if (CM_Get_Parent(out uint parent, devInst, 0) == CR_SUCCESS)
                        {
                            string? parentId = GetDeviceId(parent);
                            if (parentId != null
                                && parentId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)
                                && IsExternalChain(parent))
                            {
                                target = parentId;
                            }
                        }
                    }

                    result.Add(new Candidate(id, GetDescription(devInst), external, target));
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(hDevInfo);
            }

            return result;
        }

        /// <summary>
        /// True when the device or one of its PCI ancestors is reported removable, or when the
        /// device is not part of the local machine container.
        /// </summary>
        private static bool IsExternalChain(uint devInst)
        {
            if (IsInLocalMachineContainer(devInst) == false)
                return true;

            uint current = devInst;
            for (int depth = 0; depth < 32; depth++)
            {
                string? id = GetDeviceId(current);
                if (id == null || !id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                    break; // reached the root complex / ACPI node

                if (IsRemovable(current))
                    return true;

                if (CM_Get_Parent(out uint parent, current, 0) != CR_SUCCESS)
                    break;
                current = parent;
            }

            return false;
        }

        private static bool IsRemovable(uint devInst)
        {
            byte[] buffer = new byte[4];
            uint length = (uint)buffer.Length;
            if (CM_Get_DevNode_Registry_Property(devInst, CM_DRP_CAPABILITIES, out _, buffer, ref length, 0) != CR_SUCCESS || length < 4)
                return false;

            uint caps = BitConverter.ToUInt32(buffer, 0);
            return (caps & CM_DEVCAP_REMOVABLE) != 0;
        }

        private static bool? IsInLocalMachineContainer(uint devInst)
        {
            DEVPROPKEY key = DEVPKEY_Device_InLocalMachineContainer;
            byte[] buffer = new byte[1];
            uint size = 1;
            if (CM_Get_DevNode_Property(devInst, ref key, out uint type, buffer, ref size, 0) != CR_SUCCESS
                || type != DEVPROP_TYPE_BOOLEAN || size < 1)
                return null;

            return buffer[0] != 0;
        }

        private static string? GetDeviceId(uint devInst)
        {
            var sb = new StringBuilder(MAX_DEVICE_ID_LEN + 1);
            return CM_Get_Device_ID(devInst, sb, (uint)sb.Capacity, 0) == CR_SUCCESS ? sb.ToString() : null;
        }

        private static string? GetDescription(uint devInst)
        {
            foreach (uint prop in new[] { CM_DRP_FRIENDLYNAME, CM_DRP_DEVICEDESC })
            {
                byte[] buffer = new byte[512];
                uint length = (uint)buffer.Length;
                if (CM_Get_DevNode_Registry_Property(devInst, prop, out _, buffer, ref length, 0) == CR_SUCCESS && length > 0)
                {
                    string s = Encoding.Unicode.GetString(buffer, 0, (int)length).TrimEnd('\0');
                    if (!string.IsNullOrWhiteSpace(s))
                        return s;
                }
            }
            return null;
        }

        #region P/Invoke

        private static readonly Guid GUID_DEVCLASS_DISPLAY = new("4d36e968-e325-11ce-bfc1-08002be10318");
        private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
        private const uint DIGCF_PRESENT = 0x00000002;
        private const int CR_SUCCESS = 0;
        private const int MAX_DEVICE_ID_LEN = 200;
        private const uint CM_DRP_DEVICEDESC = 0x00000001;
        private const uint CM_DRP_FRIENDLYNAME = 0x0000000D;
        private const uint CM_DRP_CAPABILITIES = 0x00000010;
        private const uint CM_DEVCAP_REMOVABLE = 0x00000004;
        private const uint DEVPROP_TYPE_BOOLEAN = 0x00000011;

        // DEVPKEY_Device_InLocalMachineContainer {8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c}, 4
        private static readonly DEVPROPKEY DEVPKEY_Device_InLocalMachineContainer =
            new() { fmtid = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), pid = 4 };

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetClassDevsW")]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex, ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
        private const uint DN_HAS_PROBLEM = 0x00000400;
        private const uint CM_PROB_DISABLED = 22;

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Locate_DevNodeW")]
        private static extern int CM_Locate_DevNode(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_IDW")]
        private static extern int CM_Get_Device_ID(uint dnDevInst, StringBuilder Buffer, uint BufferLen, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_Registry_PropertyW")]
        private static extern int CM_Get_DevNode_Registry_Property(uint dnDevInst, uint ulProperty, out uint pulRegDataType, byte[] Buffer, ref uint pulLength, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_PropertyW")]
        private static extern int CM_Get_DevNode_Property(uint dnDevInst, ref DEVPROPKEY PropertyKey, out uint PropertyType, byte[] PropertyBuffer, ref uint PropertyBufferSize, uint ulFlags);

        #endregion
    }
}
