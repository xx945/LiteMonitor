using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LiteMonitor.src.SystemServices
{
    /// <summary>
    /// 硬件扫描器：负责硬件的发现、列举和命名逻辑 (主要服务于 UI 设置)
    /// </summary>
    public static class HardwareScanner
    {
        private static List<string>? _cachedFanList = null;
        private static List<string>? _cachedNetworkList = null;
        private static List<string>? _cachedDiskList = null;
        private static List<GpuOption>? _cachedGpuOptions = null;
        private static List<string>? _cachedMoboTempList = null;

        // 伪网卡描述关键词（NDIS 过滤器 / WAN Miniport / 内核调试网卡等）
        private static readonly string[] _pseudoNetworkDescriptionKeywords =
        {
            "QoS Packet Scheduler",
            "LightWeight Filter",
            "Native WiFi Filter Driver",
            "WAN Miniport",
            "Kernel Debug"
        };

        // SetupAPI 网络设备类
        private static readonly Guid GUID_DEVCLASS_NET = new("4D36E972-E325-11CE-BFC1-08002BE10318");
        private const int DIGCF_PRESENT = 0x02;
        private const uint DICS_FLAG_GLOBAL = 0x00000001;
        private const uint DIREG_DRV = 0x00000002;
        private const int KEY_READ = 0x20019;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

        public sealed class GpuOption
        {
            public string Label { get; set; } = "";
            public string Value { get; set; } = "";
            public string Name { get; set; } = "";
        }

        /// <summary>
        /// 清除所有扫描缓存
        /// </summary>
        public static void ClearCache()
        {
            _cachedFanList = null;
            _cachedNetworkList = null;
            _cachedDiskList = null;
            _cachedGpuOptions = null;
            _cachedMoboTempList = null;
        }

        /// <summary>
        /// 智能命名：将传感器与其所属硬件结合命名，并处理 SuperIO 芯片名的替换
        /// </summary>
        public static string GenerateSmartName(ISensor sensor, IHardware hardware, IComputer computer)
        {
            string hwName = hardware.Name;
            // 如果是 SuperIO，尝试替换为主板名
            if (hardware.HardwareType == HardwareType.SuperIO)
            {
                var mobo = computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard);
                if (mobo != null) hwName = mobo.Name;
            }
            return $"{sensor.Name} [{hwName}]";
        }

        /// <summary>
        /// 获取系统真实网卡的 LHM 硬件 Identifier 集合（形如 "/nic/%7B{GUID}%7D"，由 LHM Identifier 统一转义）。
        /// .NET 10 会枚举出 QoS/WFP 过滤器、WAN Miniport、内核调试网卡等隐藏伪网卡；
        /// 同一 PnP 设备还可能注册多个隐藏重复接口（如 WLAN / WLAN 4 / WLAN 5），
        /// 这里通过 SetupAPI 只保留系统真实网络设备对应的接口 GUID。
        /// </summary>
        public static HashSet<string> GetRealNetworkHardwareIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var presentIds = GetPresentNetworkInstanceIds();

                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;
                    if (nic.OperationalStatus == OperationalStatus.NotPresent)
                        continue;
                    if (nic.GetPhysicalAddress().GetAddressBytes().Length == 0)
                        continue;
                    if (IsPseudoNetworkDescription(nic.Description))
                        continue;
                    // SetupAPI 枚举失败时 presentIds 为空，此时不做 GUID 限制，避免误伤真实网卡
                    if (presentIds.Count > 0 && !presentIds.Contains(nic.Id))
                        continue;

                    ids.Add(new Identifier("nic", nic.Id).ToString());
                }
            }
            catch
            {
                // 读取失败时返回空集合，调用方按“不过滤”处理，避免误伤真实网卡
            }
            return ids;
        }

        /// <summary>
        /// 通过 SetupAPI 枚举当前存在的网络类设备，返回其 NetCfgInstanceId（网卡接口 GUID）。
        /// 隐藏的过滤器/重复接口不是独立设备，因此不会出现在结果中。
        /// </summary>
        private static HashSet<string> GetPresentNetworkInstanceIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Guid classGuid = GUID_DEVCLASS_NET;
            IntPtr deviceInfoSet = SetupDiGetClassDevs(ref classGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT);
            if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == INVALID_HANDLE_VALUE)
                return ids;

            try
            {
                var deviceInfo = new SP_DEVINFO_DATA();
                for (uint index = 0; ; index++)
                {
                    deviceInfo.cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>();
                    if (!SetupDiEnumDeviceInfo(deviceInfoSet, index, ref deviceInfo))
                        break;

                    string? instanceId = GetNetCfgInstanceId(deviceInfoSet, ref deviceInfo);
                    if (!string.IsNullOrEmpty(instanceId))
                        ids.Add(instanceId);
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }

            return ids;
        }

        private static string? GetNetCfgInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfo)
        {
            IntPtr hKey = SetupDiOpenDevRegKey(deviceInfoSet, ref deviceInfo,
                DICS_FLAG_GLOBAL, 0, DIREG_DRV, KEY_READ);
            if (hKey == IntPtr.Zero || hKey == INVALID_HANDLE_VALUE)
                return null;

            using var key = RegistryKey.FromHandle(new SafeRegistryHandle(hKey, ownsHandle: true));
            return key.GetValue("NetCfgInstanceId") as string;
        }

        /// <summary>
        /// 判断网卡描述是否属于 NDIS 过滤器、WAN Miniport、内核调试网卡等伪网卡。
        /// </summary>
        private static bool IsPseudoNetworkDescription(string? description)
        {
            if (string.IsNullOrEmpty(description)) return false;

            foreach (var keyword in _pseudoNetworkDescriptionKeywords)
            {
                if (description.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 判断 LHM 网卡硬件是否为系统真实网卡；非 Network 硬件一律返回 true。
        /// </summary>
        public static bool IsRealNetworkHardware(IHardware hw, HashSet<string>? realIds = null)
        {
            if (hw.HardwareType != HardwareType.Network) return true;

            realIds ??= GetRealNetworkHardwareIds();
            if (realIds.Count == 0) return true;

            return realIds.Contains(hw.Identifier?.ToString() ?? "");
        }

        /// <summary>
        /// 列出所有网卡名称
        /// </summary>
        public static List<string> ListAllNetworks(IComputer computer)
        {
            if (_cachedNetworkList != null && _cachedNetworkList.Count > 0)
                return _cachedNetworkList.ToList();

            var realIds = GetRealNetworkHardwareIds();
            var list = computer.Hardware
                .Where(h => h.HardwareType == HardwareType.Network && IsRealNetworkHardware(h, realIds))
                .Select(h => h.Name).Distinct().ToList();

            if (list.Count > 0) _cachedNetworkList = list;
            return list.ToList();
        }

        /// <summary>
        /// 列出所有硬盘名称
        /// </summary>
        public static List<string> ListAllDisks(IComputer computer)
        {
            if (_cachedDiskList != null && _cachedDiskList.Count > 0)
                return _cachedDiskList.ToList();

            var list = computer.Hardware
                .Where(h => h.HardwareType == HardwareType.Storage)
                .Select(h => h.Name).Distinct().ToList();

            if (list.Count > 0) _cachedDiskList = list;
            return list.ToList();
        }

        /// <summary>
        /// 列出所有显卡名称，供旧调用点使用。
        /// </summary>
        public static List<string> ListAllGpus(IComputer computer)
        {
            return ListAllGpuOptions(computer).Select(x => x.Label).ToList();
        }

        /// <summary>
        /// 列出所有显卡选项，Value 使用硬件 Identifier，避免同型号多显卡被合并。
        /// </summary>
        public static List<GpuOption> ListAllGpuOptions(IComputer computer)
        {
            if (_cachedGpuOptions != null && _cachedGpuOptions.Count > 0)
                return CloneGpuOptions(_cachedGpuOptions);

            var gpus = computer.Hardware.Where(IsGpuHardware).ToList();
            var nameCounts = gpus
                .GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var nameIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var list = new List<GpuOption>();

            foreach (var gpu in gpus)
            {
                string name = gpu.Name ?? "";
                nameIndexes.TryGetValue(name, out int currentIndex);
                currentIndex++;
                nameIndexes[name] = currentIndex;

                bool duplicatedName = nameCounts.TryGetValue(name, out int count) && count > 1;
                string label = duplicatedName ? $"{name} #{currentIndex}" : name;

                list.Add(new GpuOption
                {
                    Label = label,
                    Value = GetHardwareValue(gpu),
                    Name = name
                });
            }

            if (list.Count > 0) _cachedGpuOptions = CloneGpuOptions(list);
            return CloneGpuOptions(list);
        }

        public static IHardware? FindGpuByConfig(IComputer computer, string configValue)
        {
            if (string.IsNullOrWhiteSpace(configValue)) return null;

            var gpus = computer.Hardware.Where(IsGpuHardware).ToList();
            var byIdentifier = gpus.FirstOrDefault(h =>
                string.Equals(GetHardwareValue(h), configValue, StringComparison.OrdinalIgnoreCase));
            if (byIdentifier != null) return byIdentifier;

            // 兼容旧配置：旧版本保存的是显卡名。若同名多卡，旧值无法唯一定位，交给自动模式。
            var byName = gpus.Where(h => string.Equals(h.Name, configValue, StringComparison.OrdinalIgnoreCase)).ToList();
            return byName.Count == 1 ? byName[0] : null;
        }

        public static GpuOption? FindGpuOptionByConfig(IComputer computer, string configValue)
        {
            if (string.IsNullOrWhiteSpace(configValue)) return null;

            var options = ListAllGpuOptions(computer);
            var byValue = options.FirstOrDefault(o =>
                string.Equals(o.Value, configValue, StringComparison.OrdinalIgnoreCase));
            if (byValue != null) return byValue;

            var byName = options.Where(o => string.Equals(o.Name, configValue, StringComparison.OrdinalIgnoreCase)).ToList();
            return byName.Count == 1 ? byName[0] : null;
        }

        public static bool IsGpuHardware(IHardware hw)
        {
            return hw.HardwareType == HardwareType.GpuNvidia ||
                   hw.HardwareType == HardwareType.GpuAmd ||
                   hw.HardwareType == HardwareType.GpuIntel;
        }

        private static string GetHardwareValue(IHardware hardware)
        {
            string identifier = hardware.Identifier?.ToString() ?? "";
            return string.IsNullOrWhiteSpace(identifier) ? (hardware.Name ?? "") : identifier;
        }

        private static List<GpuOption> CloneGpuOptions(List<GpuOption> source)
        {
            return source
                .Select(x => new GpuOption { Label = x.Label, Value = x.Value, Name = x.Name })
                .ToList();
        }

        /// <summary>
        /// 列出所有风扇传感器 (排除 CPU/GPU 等核心自带风扇，主要针对主板/机箱风扇)
        /// </summary>
        public static List<string> ListAllFans(IComputer computer, object syncLock)
        {
            if (_cachedFanList != null && _cachedFanList.Count > 0)
                return _cachedFanList.ToList();

            var list = new List<string>();
            lock (syncLock)
            {
                void Scan(IHardware hw)
                {
                    bool isExcluded = hw.HardwareType == HardwareType.GpuNvidia || hw.HardwareType == HardwareType.GpuAmd ||
                                      hw.HardwareType == HardwareType.GpuIntel || hw.HardwareType == HardwareType.Cpu ||
                                      hw.HardwareType == HardwareType.Storage || hw.HardwareType == HardwareType.Memory ||
                                      hw.HardwareType == HardwareType.Network;

                    if (!isExcluded)
                    {
                        foreach (var s in hw.Sensors)
                        {
                            if (s.SensorType == SensorType.Fan) 
                                list.Add(GenerateSmartName(s, hw, computer));
                        }
                    }
                    foreach (var sub in hw.SubHardware) Scan(sub);
                }
                foreach (var hw in computer.Hardware) Scan(hw);
            }

            list.Sort();
            var final = list.Distinct().ToList();
            if (final.Count > 0) _cachedFanList = final;
            return final.ToList();
        }

        /// <summary>
        /// 列出所有适合作为主板/系统温度的传感器
        /// </summary>
        public static List<string> ListAllMoboTemps(IComputer computer, object syncLock)
        {
            if (_cachedMoboTempList != null && _cachedMoboTempList.Count > 0)
                return _cachedMoboTempList.ToList();

            var list = new List<string>();
            lock (syncLock)
            {
                void Scan(IHardware hw)
                {
                    bool isExcluded = hw.HardwareType == HardwareType.Cpu || hw.HardwareType == HardwareType.GpuNvidia ||
                                      hw.HardwareType == HardwareType.GpuAmd || hw.HardwareType == HardwareType.GpuIntel ||
                                      hw.HardwareType == HardwareType.Storage || hw.HardwareType == HardwareType.Memory ||
                                      hw.HardwareType == HardwareType.Network;

                    if (!isExcluded)
                    {
                        foreach (var s in hw.Sensors)
                        {
                            if (s.SensorType == SensorType.Temperature) 
                                list.Add(GenerateSmartName(s, hw, computer));
                        }
                    }
                    foreach (var sub in hw.SubHardware) Scan(sub);
                }
                foreach (var hw in computer.Hardware) Scan(hw);
            }

            list.Sort();
            var final = list.Distinct().ToList();
            if (final.Count > 0) _cachedMoboTempList = final;
            return final.ToList();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, int flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiOpenDevRegKey(
            IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData,
            uint scope,
            uint hwProfile,
            uint keyType,
            int samDesired);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
    }
}
