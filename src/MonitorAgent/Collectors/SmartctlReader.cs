using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using MonitorAgent.Infrastructure;
using Newtonsoft.Json.Linq;

namespace MonitorAgent.Collectors
{
    static class SmartctlReader
    {
        // Solo rutas fijas: el servicio corre como LocalSystem y no debe ejecutar lo que haya en el PATH.
        public static string Find()
        {
            var candidates = new[]
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "smartmontools", "smartctl.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "smartmontools", "bin", "smartctl.exe")
            };
            foreach (var candidate in candidates)
                if (File.Exists(candidate)) return candidate;
            return null;
        }

        // /dev/pdN es el mismo número que el DeviceId de MSFT_PhysicalDisk.
        public static JObject Read(string smartctl, string deviceId)
        {
            if (smartctl == null || !int.TryParse(deviceId, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return null;

            var psi = new ProcessStartInfo(smartctl, "-j -a /dev/pd" + number.ToString(CultureInfo.InvariantCulture))
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var process = Process.Start(psi))
            {
                if (process == null) return null;
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(30000))
                {
                    process.Kill();
                    Log.Error("smartctl: tiempo agotado en el disco " + deviceId);
                    return null;
                }
                // El código de salida es una máscara de bits y puede ser distinto de 0 con datos válidos.
                return JObject.Parse(output.Result);
            }
        }
    }
}
