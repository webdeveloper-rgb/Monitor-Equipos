using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Management;
using MonitorAgent.Infrastructure;
using MonitorAgent.Models;

namespace MonitorAgent.Collectors
{
    sealed class DiskCollector : ICollector
    {
        const string StorageNamespace = @"root\Microsoft\Windows\Storage";

        public string Name => "disks";

        // Resultado del sondeo smartctl: se calcula una sola vez por ciclo.
        static List<SmartctlDiskInfo> _smartctlCache;
        static DateTime _smartctlCacheTime;

        public void Collect(Report report, CollectorContext context)
        {
            var smartctlDisks = GetSmartctlDisks();
            foreach (var d in Wmi.Query(StorageNamespace, "SELECT * FROM MSFT_PhysicalDisk"))
            {
                var info = new DiskInfo
                {
                    DeviceId = d.Str("DeviceId"),
                    Model = d.Str("FriendlyName"),
                    SerialNumber = d.Str("SerialNumber"),
                    FirmwareVersion = d.Str("FirmwareVersion"),
                    MediaType = MediaType(d.Int("MediaType")),
                    BusType = BusType(d.Int("BusType")),
                    SizeBytes = d.ULong("Size"),
                    HealthStatus = Health(d.Int("HealthStatus"))
                };

                try
                {
                    var statusValues = d["OperationalStatus"] as Array;
                    if (statusValues != null)
                    {
                        var statuses = statusValues.Cast<object>()
                            .Select(Status)
                            .Where(status => status != null)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (statuses.Count > 0)
                        {
                            info.OperationalStatus = string.Join(", ", statuses);
                            if (statuses.Contains("Predictive Failure", StringComparer.OrdinalIgnoreCase))
                                info.PredictiveFailure = true;
                            else if (statuses.Any(status => !string.Equals(status, "Unknown", StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(status, "Other", StringComparison.OrdinalIgnoreCase)))
                                info.PredictiveFailure = false;
                        }
                    }
                }
                catch { /* algunos proveedores de almacenamiento no exponen OperationalStatus */ }

                try
                {
                    var counters = new List<ManagementObject>();
                    try { foreach (ManagementObject r in d.GetRelated("MSFT_StorageReliabilityCounter")) counters.Add(r); }
                    catch { /* GetRelated no resuelve en algunos proveedores */ }
                    // Fallback: si la asociación no devuelve nada, consultar todos los contadores y emparejar por ObjectId.
                    if (counters.Count == 0)
                    {
                        try
                        {
                            var all = Wmi.Query(StorageNamespace, "SELECT * FROM MSFT_StorageReliabilityCounter");
                            var diskObjectId = d.Str("ObjectId");
                            foreach (var r in all)
                            {
                                var counterObjectId = r.Str("ObjectId") ?? "";
                                if (!string.IsNullOrEmpty(diskObjectId) && counterObjectId.IndexOf(diskObjectId, StringComparison.OrdinalIgnoreCase) >= 0)
                                    counters.Add(r);
                            }
                            if (counters.Count == 0 && all.Count == 1)
                                counters.Add(all[0]);
                        }
                        catch { /* sin contadores disponibles */ }
                    }

                    foreach (ManagementObject r in counters)
                    {
                        var wear = r.Int("Wear");
                        // El desgaste solo aplica a medios flash (SSD/SCM); en HDD se deja nulo para no dar una vida útil engañosa.
                        if ((info.MediaType == "SSD" || info.MediaType == "SCM") && wear != null && wear >= 0 && wear <= 100)
                        {
                            info.WearPercent = wear;
                            info.LifeLeftPercent = 100 - wear;
                        }
                        CopyIfAvailable(r.Int("Temperature"), value => info.TemperatureC = value);
                        CopyIfAvailable(r.Int("TemperatureMax"), value => info.TemperatureMaxC = value);
                        CopyIfAvailable(r.ULong("PowerOnHours"), value => info.PowerOnHours = value);
                        CopyCounter(r.ULong("ReadErrorsTotal"), value => info.ReadErrorsTotal = value);
                        CopyCounter(r.ULong("ReadErrorsCorrected"), value => info.ReadErrorsCorrected = value);
                        CopyCounter(r.ULong("ReadErrorsUncorrected"), value => info.ReadErrorsUncorrected = value);
                        CopyCounter(r.ULong("WriteErrorsTotal"), value => info.WriteErrorsTotal = value);
                        CopyCounter(r.ULong("WriteErrorsCorrected"), value => info.WriteErrorsCorrected = value);
                        CopyCounter(r.ULong("WriteErrorsUncorrected"), value => info.WriteErrorsUncorrected = value);
                        CopyCounter(r.ULong("ReadLatencyMax"), value => info.ReadLatencyMaxMs = value);
                        CopyCounter(r.ULong("WriteLatencyMax"), value => info.WriteLatencyMaxMs = value);
                        CopyCounter(r.ULong("FlushLatencyMax"), value => info.FlushLatencyMaxMs = value);
                        CopyIfAvailable(r.ULong("StartStopCycleCount"), value => info.StartStopCycleCount = value);
                        CopyIfAvailable(r.ULong("StartStopCycleCountMax"), value => info.StartStopCycleCountMax = value);
                        CopyIfAvailable(r.ULong("LoadUnloadCycleCount"), value => info.LoadUnloadCycleCount = value);
                        CopyIfAvailable(r.ULong("LoadUnloadCycleCountMax"), value => info.LoadUnloadCycleCountMax = value);
                    }
                    // Fallback con smartctl (si está disponible): más fiable, lee el SMART nativo.
                    if (info.WearPercent == null)
                    {
                        var match = FindSmartctlDisk(smartctlDisks, info);
                        if (match != null && match.LifeLeftPercent.HasValue)
                        {
                            info.LifeLeftPercent = match.LifeLeftPercent.Value;
                            info.WearPercent = 100 - match.LifeLeftPercent.Value;
                        }
                    }
                    if (counters.Count == 0 && info.WearPercent == null)
                        Log.Info("Disco sin contadores de fiabilidad ni Wear: " + info.Model);
                }
                catch { /* disco sin contadores de fiabilidad (USB, RAID, etc.) */ }

                report.Disks.Add(info);
            }
        }

        static void CopyIfAvailable<T>(T? value, Action<T> set) where T : struct
        {
            if (value.HasValue) set(value.Value);
        }

        static void CopyCounter(ulong? value, Action<string> set)
        {
            if (value.HasValue) set(value.Value.ToString(CultureInfo.InvariantCulture));
        }

        static string Status(object value)
        {
            if (value == null) return null;
            int? code;
            try { code = Convert.ToInt32(value); }
            catch { return value.ToString(); }
            switch (code)
            {
                case 0: return "Unknown";
                case 1: return "Other";
                case 2: return "OK";
                case 3: return "Degraded";
                case 4: return "Stressed";
                case 5: return "Predictive Failure";
                case 6: return "Error";
                case 7: return "Non-Recoverable Error";
                case 8: return "Starting";
                case 9: return "Stopping";
                case 10: return "Stopped";
                case 11: return "In Service";
                case 12: return "No Contact";
                case 13: return "Lost Communication";
                case 14: return "Aborted";
                case 15: return "Dormant";
                case 16: return "Supporting Entity in Error";
                case 17: return "Completed";
                case 18: return "Power Mode";
                case 19: return "Relocating";
                case 20: return "Rebuild";
                case 21: return "Reconstructing";
                case 22: return "Spare";
                default: return "Status " + code.Value;
            }
        }

        static string MediaType(int? v)
        {
            switch (v) { case 3: return "HDD"; case 4: return "SSD"; case 5: return "SCM"; default: return "Unspecified"; }
        }

        static string BusType(int? v)
        {
            switch (v)
            {
                case 1: return "SCSI"; case 3: return "ATA"; case 7: return "USB"; case 8: return "RAID";
                case 10: return "SAS"; case 11: return "SATA"; case 12: return "SD"; case 13: return "MMC";
                case 14: return "Virtual"; case 16: return "StorageSpaces"; case 17: return "NVMe";
                case null: return null;
                default: return "Other(" + v + ")";
            }
        }

        static string Health(int? v)
        {
            switch (v) { case 0: return "Healthy"; case 1: return "Warning"; case 2: return "Unhealthy"; case 5: return "Unknown"; default: return "Unknown"; }
        }

        sealed class SmartctlDiskInfo
        {
            public string Device { get; set; }
            public string Type { get; set; }
            public string SerialNumber { get; set; }
            public string Model { get; set; }
            public int? LifeLeftPercent { get; set; }
        }

        static List<SmartctlDiskInfo> GetSmartctlDisks()
        {
            var result = new List<SmartctlDiskInfo>();
            var smartctl = FindSmartctl();
            if (smartctl == null) return result;

            // Caché de 60 s para no repetir el sondeo si Collect se llama varias veces.
            if (_smartctlCache != null && (DateTime.UtcNow - _smartctlCacheTime).TotalSeconds < 60)
                return _smartctlCache;

            try
            {
                // Obtener lista de dispositivos y tipos.
                var psi = new ProcessStartInfo(smartctl, "--scan")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                string scanOutput;
                using (var p = Process.Start(psi))
                {
                    if (p == null) { _smartctlCache = result; _smartctlCacheTime = DateTime.UtcNow; return result; }
                    scanOutput = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(15000);
                }

                foreach (var line in scanOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    // Formato: /dev/sda -d ata # /dev/sda, ATA device
                    var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 3 || parts[1] != "-d") continue;
                    var device = parts[0];
                    var type = parts[2];

                    var info = new SmartctlDiskInfo { Device = device, Type = type };
                    try
                    {
                        var psi2 = new ProcessStartInfo(smartctl, "-d " + type + " -A " + device)
                        {
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        string output;
                        using (var p2 = Process.Start(psi2))
                        {
                            if (p2 == null) continue;
                            output = p2.StandardOutput.ReadToEnd();
                            p2.WaitForExit(15000);
                        }

                        foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var l = rawLine;
                            // Serial number
                            if (info.SerialNumber == null && l.IndexOf("Serial Number", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                var sp = l.Split(':');
                                if (sp.Length >= 2) info.SerialNumber = sp[1].Trim();
                            }
                            // Model
                            if (info.Model == null && (l.IndexOf("Device Model", StringComparison.OrdinalIgnoreCase) >= 0
                                || l.IndexOf("Model Number", StringComparison.OrdinalIgnoreCase) >= 0))
                            {
                                var sp = l.Split(':');
                                if (sp.Length >= 2) info.Model = sp[1].Trim();
                            }
                            // NVMe: Percentage Used
                            if (l.IndexOf("Percentage Used", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                l.IndexOf("Percentage_Used", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                var sp = l.Split(':');
                                if (sp.Length >= 2)
                                {
                                    var num = new string(sp[1].Where(c => char.IsDigit(c)).ToArray());
                                    if (int.TryParse(num, out var used) && used >= 0 && used <= 100)
                                        info.LifeLeftPercent = 100 - used;
                                }
                            }
                            // ATA: atributos de desgaste (valor normalizado = % vida restante)
                            if (info.LifeLeftPercent == null &&
                                (l.IndexOf("Wearout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 l.IndexOf("Wear_Leveling", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 l.IndexOf("Wear Leveling", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 l.IndexOf("Life_Left", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 l.IndexOf("Life Left", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 l.IndexOf("SSD_Life", StringComparison.OrdinalIgnoreCase) >= 0))
                            {
                                foreach (var token in l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                                {
                                    if (token.Length == 3 && int.TryParse(token, out var val) && val >= 0 && val <= 100)
                                    {
                                        info.LifeLeftPercent = val;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                    result.Add(info);
                }
            }
            catch { }

            _smartctlCache = result;
            _smartctlCacheTime = DateTime.UtcNow;
            return result;
        }

        static SmartctlDiskInfo FindSmartctlDisk(List<SmartctlDiskInfo> list, DiskInfo disk)
        {
            if (list == null || list.Count == 0) return null;
            // Emparejar por número de serie.
            if (!string.IsNullOrWhiteSpace(disk.SerialNumber))
            {
                foreach (var s in list)
                {
                    if (!string.IsNullOrWhiteSpace(s.SerialNumber) &&
                        string.Equals(s.SerialNumber.Trim(), disk.SerialNumber.Trim(), StringComparison.OrdinalIgnoreCase))
                        return s;
                }
            }
            // Emparejar por modelo.
            if (!string.IsNullOrWhiteSpace(disk.Model))
            {
                foreach (var s in list)
                {
                    if (!string.IsNullOrWhiteSpace(s.Model) &&
                        s.Model.IndexOf(disk.Model, StringComparison.OrdinalIgnoreCase) >= 0)
                        return s;
                }
            }
            return null;
        }

        static string FindSmartctl()
        {
            try
            {
                var appDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName);
                if (!string.IsNullOrEmpty(appDir))
                {
                    var local = Path.Combine(appDir, "smartctl.exe");
                    if (File.Exists(local)) return local;
                }
                foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                {
                    try
                    {
                        var candidate = Path.Combine(dir.Trim(), "smartctl.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
                }
                foreach (var candidate in new[]
                {
                    @"C:\Program Files\smartmontools\bin\smartctl.exe",
                    @"C:\Program Files (x86)\smartmontools\bin\smartctl.exe"
                })
                {
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }
            return null;
        }

        static int? TrySmartctlWear(string deviceId)
        {
            var smartctl = FindSmartctl();
            if (smartctl == null) return null;
            if (!int.TryParse(deviceId, out var idx)) return null;

            // Algunos discos requieren especificar el tipo de dispositivo (-d).
            foreach (var args in new[]
            {
                "-d nvme -A \\\\.\\PhysicalDrive" + idx,
                "-d ata -A \\\\.\\PhysicalDrive" + idx,
                "-d sat -A \\\\.\\PhysicalDrive" + idx,
                "-A \\\\.\\PhysicalDrive" + idx
            })
            {
                try
                {
                    var psi = new ProcessStartInfo(smartctl, args)
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p == null) continue;
                        string output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(15000);
                        foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var line = rawLine;
                            // NVMe: "Percentage Used"
                            if (line.IndexOf("Percentage Used", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                line.IndexOf("Percentage_Used", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                var parts = line.Split(':');
                                if (parts.Length >= 2)
                                {
                                    var num = new string(parts[1].Where(c => char.IsDigit(c)).ToArray());
                                    if (int.TryParse(num, out var used) && used >= 0 && used <= 100)
                                        return 100 - used;
                                }
                            }

                            // ATA/SATA: atributos de desgaste (el valor normalizado es el % de vida restante).
                            if (line.IndexOf("Wearout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                line.IndexOf("Wear_Leveling", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                line.IndexOf("Wear Leveling", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                line.IndexOf("Life_Left", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                line.IndexOf("Life Left", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                line.IndexOf("SSD_Life", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                // El valor normalizado es el primer token de 3 dígitos (000-100).
                                foreach (var token in line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                                {
                                    if (token.Length == 3 && int.TryParse(token, out var val) && val >= 0 && val <= 100)
                                    {
                                        return val;
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
            }
            return null;
        }
    }
}
