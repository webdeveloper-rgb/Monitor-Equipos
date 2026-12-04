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

        public void Collect(Report report, CollectorContext context)
        {
            var psWear = GetPowerShellWear();
            var smartctl = SmartctlReader.Find();
            if (smartctl == null) Log.Info("smartctl no encontrado: la salud de los discos quedará sin datos salvo aviso de Windows.");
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
                    // Fallback: si la asociaciÃ³n no devuelve nada, consultar todos los contadores y emparejar por ObjectId.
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
                        // El desgaste solo aplica a medios flash (SSD/SCM); en HDD se deja nulo para no dar una vida Ãºtil engaÃ±osa.
                        // Tratar 0 como "sin dato" (muchos drivers reportan 0 cuando no hay contador real).
                        if (wear != null && wear > 0 && wear <= 100)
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
                    // Fallback con PowerShell Get-PhysicalDisk / Get-StorageReliabilityCounter.
                    // Fallback 1: PowerShell Get-PhysicalDisk / Get-StorageReliabilityCounter.
                    if (info.WearPercent == null && psWear != null && psWear.TryGetValue(info.DeviceId ?? "", out var psWearValue) && psWearValue > 0 && psWearValue <= 100)
                    {
                        info.WearPercent = psWearValue;
                        info.LifeLeftPercent = 100 - psWearValue;
                    }
                }
                catch { /* disco sin contadores de fiabilidad (USB, RAID, etc.) */ }

                // smartctl manda sobre los contadores de Windows cuando hay dato.
                try
                {
                    var data = SmartctlReader.Read(smartctl, info.DeviceId);
                    if (data != null) SmartEvaluator.Apply(info, data);
                }
                catch (Exception ex) { Log.Error("smartctl disco " + info.DeviceId + ": " + ex.Message); }
                SmartEvaluator.ApplyWindowsStatus(info);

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

        static Dictionary<string, int> GetPowerShellWear()
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(powershell)) return result;

                var psi = new ProcessStartInfo(powershell,
                    "-NoLogo -NoProfile -NonInteractive -Command \"Get-PhysicalDisk | ForEach-Object { $d=$_; $c=$d | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue; if ($c -and $c.Wear -ne $null) { Write-Output ($d.DeviceId + '|' + $c.Wear) } }\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return result;
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(30000);
                    foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = line.Split('|');
                        if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out var wear) && wear >= 0 && wear <= 100)
                            result[parts[0].Trim()] = wear;
                    }
                }
            }
            catch (Exception ex) { Log.Error("PowerShell wear: " + ex.Message); }
            return result;
        }
    }
}
