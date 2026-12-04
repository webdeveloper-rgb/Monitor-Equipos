using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MonitorAgent.Models;
using Newtonsoft.Json.Linq;

namespace MonitorAgent.Collectors
{
    // Reglas orientadas a las de CrystalDiskInfo; no es una copia exacta de su lógica.
    static class SmartEvaluator
    {
        const int LifeCautionPercent = 10;

        // Nombres de drivedb.h cuyo valor normalizado representa la vida restante.
        static readonly string[] LifeAttributes =
        {
            "SSD_Life_Left", "Media_Wearout_Indicator", "Percent_Lifetime_Remain",
            "Remaining_Lifetime_Perc", "Wear_Leveling_Count"
        };

        public static void Apply(DiskInfo disk, JObject data)
        {
            var temperature = (int?)data.SelectToken("temperature.current");
            if (temperature > 0) disk.TemperatureC = temperature;
            var hours = (ulong?)data.SelectToken("power_on_time.hours");
            if (hours != null) disk.PowerOnHours = hours;

            var bad = new List<string>();
            var caution = new List<string>();
            var passed = (bool?)data.SelectToken("smart_status.passed");
            if (passed == false) bad.Add("SMART declara fallo");

            var nvme = data["nvme_smart_health_information_log"] as JObject;
            var table = data.SelectToken("ata_smart_attributes.table") as JArray;
            int? life = null;

            if (nvme != null)
            {
                var warning = (int?)nvme["critical_warning"];
                var spare = (int?)nvme["available_spare"];
                var threshold = (int?)nvme["available_spare_threshold"];
                var used = (long?)nvme["percentage_used"];
                disk.NvmeCriticalWarning = warning;
                disk.NvmeAvailableSpare = spare;
                disk.NvmeAvailableSpareThreshold = threshold;
                disk.NvmeMediaErrors = nvme["media_errors"]?.ToString();
                if (used != null) life = (int)Math.Max(0, 100 - used.Value);

                // El bit 0x02 es temperatura: se avisa aparte y no cambia la salud.
                if (warning != null && (warning.Value & 0x02) != 0) disk.TemperatureAlert = true;
                if (warning != null && (warning.Value & ~0x02) != 0) bad.Add("Aviso crítico NVMe 0x" + warning.Value.ToString("X2"));
                if (spare != null && threshold != null)
                {
                    if (spare < threshold) bad.Add("Reserva NVMe bajo el umbral");
                    else if (spare == threshold && threshold < 100) caution.Add("Reserva NVMe en el umbral");
                }
            }

            if (table != null && table.Count > 0)
            {
                disk.SmartAttributes = table.OfType<JObject>().Select(a => new SmartAttribute
                {
                    Id = (int)a["id"],
                    Name = (string)a["name"],
                    Value = (int?)a["value"],
                    Worst = (int?)a["worst"],
                    Threshold = (int?)a["thresh"],
                    Raw = a.SelectToken("raw.value")?.ToString()
                }).ToList();

                foreach (var a in table.OfType<JObject>())
                {
                    var id = (int)a["id"];
                    var value = (int?)a["value"];
                    var threshold = (int?)a["thresh"];
                    var prefailure = (bool?)a.SelectToken("flags.prefailure") == true;
                    if (prefailure && threshold > 0 && value <= threshold)
                        bad.Add("Atributo " + id.ToString("X2") + " en su umbral de fallo");

                    if ((id == 0x05 || id == 0xC5 || id == 0xC6)
                        && ulong.TryParse(a.SelectToken("raw.value")?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var raw)
                        && raw > 0)
                        caution.Add("Atributo " + id.ToString("X2") + " = " + raw.ToString(CultureInfo.InvariantCulture));
                }

                var endurance = (int?)data.SelectToken("endurance_used.current_percent");
                if (endurance != null) life = Math.Max(0, 100 - endurance.Value);
                else if (disk.MediaType == "SSD" || (int?)data["rotation_rate"] == 0)
                {
                    foreach (var name in LifeAttributes)
                    {
                        var attribute = disk.SmartAttributes.FirstOrDefault(a => a.Name == name);
                        if (attribute?.Value >= 0 && attribute.Value <= 100) { life = attribute.Value; break; }
                    }
                }
            }

            if (life != null)
            {
                disk.LifeLeftPercent = life;
                disk.WearPercent = 100 - life;
                if (life <= LifeCautionPercent) caution.Add("Vida restante " + life + " %");
            }

            // Un "passed" sin atributos ni registro NVMe no basta para decir que el disco está bien.
            var hasDetail = nvme != null || (table != null && table.Count > 0);
            if (!hasDetail && bad.Count == 0) return;

            disk.HealthSource = "smartctl";
            disk.HealthAssessment = bad.Count > 0 ? "Bad" : caution.Count > 0 ? "Caution" : "Good";
            disk.HealthReasons.AddRange(bad);
            disk.HealthReasons.AddRange(caution);
        }

        // Windows solo puede empeorar el resultado, nunca declarar un disco como bueno.
        public static void ApplyWindowsStatus(DiskInfo disk)
        {
            if (disk.HealthStatus == "Unhealthy" || disk.PredictiveFailure == true)
            {
                disk.HealthAssessment = "Bad";
                disk.HealthReasons.Add("Windows avisa de fallo");
                disk.HealthSource = disk.HealthSource ?? "windows";
            }
            else if (disk.HealthStatus == "Warning" && disk.HealthAssessment != "Bad")
            {
                disk.HealthAssessment = "Caution";
                disk.HealthReasons.Add("Windows muestra advertencia");
                disk.HealthSource = disk.HealthSource ?? "windows";
            }
        }
    }
}
