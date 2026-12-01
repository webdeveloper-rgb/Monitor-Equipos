using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MonitorAgent.Api;
using MonitorAgent.Infrastructure;

namespace MonitorAgent.Cli
{
    static class ServiceSetup
    {
        public static void Install(Dictionary<string, string> options)
        {
            RequireAdmin();

            var cfg = AgentConfig.Load();
            if (options.TryGetValue("url", out var url) && url != "") cfg.ApiUrl = url;
            if (options.TryGetValue("token", out var token) && token != "") cfg.ApiToken = token;
            if (options.TryGetValue("update-manifest", out var updateManifest) && updateManifest != "")
                cfg.UpdateManifestUrl = updateManifest.Trim();
            if (options.TryGetValue("rustdesk-id", out var rustDeskId) && rustDeskId != "")
            {
                rustDeskId = rustDeskId.Trim();
                if (!Regex.IsMatch(rustDeskId, @"\A[A-Za-z0-9][A-Za-z0-9 ._-]{0,127}\z"))
                    throw new InvalidOperationException("--rustdesk-id no tiene un formato válido.");
                cfg.RustDeskId = rustDeskId;
            }
            if (options.TryGetValue("rustdesk-password", out var rustDeskPassword) && rustDeskPassword != "")
            {
                rustDeskPassword = rustDeskPassword.Trim();
                if (!Regex.IsMatch(rustDeskPassword, @"\A[A-Za-z0-9!@#$%^&*()_+=.,?-]{6,64}\z"))
                    throw new InvalidOperationException("--rustdesk-password no tiene un formato válido.");
                cfg.RustDeskPassword = rustDeskPassword;
            }
            if (options.TryGetValue("client-note", out var clientNote) && !string.IsNullOrWhiteSpace(clientNote))
            {
                clientNote = clientNote.Trim();
                if (clientNote.Length > 160 || clientNote.Any(char.IsControl))
                    throw new InvalidOperationException("--client-note admite hasta 160 caracteres sin controles.");
                cfg.ClientNote = clientNote;
            }
            if (options.TryGetValue("interval", out var iv) && int.TryParse(iv, out var minutes)) cfg.IntervalMinutes = minutes;
            if (string.IsNullOrWhiteSpace(cfg.ApiUrl)) throw new InvalidOperationException("Falta --url");
            if (!Uri.TryCreate(cfg.ApiUrl, UriKind.Absolute, out var ingestUri) || ingestUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("--url debe ser una URL HTTPS absoluta.");
            if (!string.IsNullOrWhiteSpace(cfg.UpdateManifestUrl)
                && (!Uri.TryCreate(cfg.UpdateManifestUrl, UriKind.Absolute, out var updateUri)
                    || updateUri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("--update-manifest debe ser una URL HTTPS absoluta.");

            var enrollmentCode = options.TryGetValue("enroll-code", out var code) ? code : "";
            if (!string.IsNullOrEmpty(enrollmentCode))
            {
                if (!Regex.IsMatch(enrollmentCode, @"\Amre_[0-9a-f]{48}\z"))
                    throw new InvalidOperationException("--enroll-code no tiene un formato válido.");

                if (!Regex.IsMatch(cfg.ApiToken ?? "", @"\Amra_[0-9a-f]{64}\z"))
                    cfg.ApiToken = ApiClient.CreateDeviceToken();
                cfg.Save();

                var state = AgentState.Load();
                if (!ApiClient.Enroll(cfg.ApiUrl, enrollmentCode, state.MachineId, cfg.ApiToken, out var enrollmentError))
                    throw new InvalidOperationException(enrollmentError);

                Directory.CreateDirectory(AppInfo.DataDir);
                File.WriteAllText(AppInfo.EnrollmentMarkerFile, DateTime.UtcNow.ToString("o"));
            }
            else if (!Regex.IsMatch(cfg.ApiToken ?? "", @"\A(?:mra_[0-9a-f]{64}|sbr_[0-9a-f]{64})\z"))
            {
                throw new InvalidOperationException("Falta una credencial válida. Usa --token o --enroll-code.");
            }

            cfg.Save();

            string exe = Process.GetCurrentProcess().MainModule.FileName;
            string name = AppInfo.ServiceName;
            StopExistingService(name);

            // No se especifica 'obj=' para usar la cuenta predeterminada (LocalSystem): evita fallos
            // en equipos con Windows en otros idiomas donde el nombre de la cuenta está localizado.
            int result = Sc("config " + name + " binPath= \"" + exe + "\" start= delayed-auto DisplayName= \"Monitor Agent\"");
            if (result != 0)
            {
                result = Sc("create " + name + " binPath= \"" + exe + "\" start= delayed-auto DisplayName= \"Monitor Agent\"");
                if (result != 0)
                    throw new InvalidOperationException("No se pudo crear ni actualizar el servicio MonitorAgent (sc.exe " + result + ").");
            }
            if (Sc("description " + name + " \"Agente de monitorizacion de hardware y eventos\"") != 0)
                throw new InvalidOperationException("No se pudo actualizar la descripcion del servicio MonitorAgent.");
            Sc("failure " + name + " reset= 86400 actions= restart/60000/restart/60000/restart/60000");
            int startResult = Sc("start " + name);
            // 0 = iniciado, 1056 = ya estaba en ejecución: ambos son aceptables.
            if (startResult != 0 && startResult != 1056)
                throw new InvalidOperationException("No se pudo iniciar el servicio MonitorAgent (sc.exe " + startResult + ").");
            Console.WriteLine("Instalado. Config en: " + AppInfo.DataDir);
        }

        static void StopExistingService(string name)
        {
            using (var service = ServiceController.GetServices().FirstOrDefault(s =>
                string.Equals(s.ServiceName, name, StringComparison.OrdinalIgnoreCase)))
            {
                if (service == null || service.Status == ServiceControllerStatus.Stopped)
                    return;
                try
                {
                    if (service.Status != ServiceControllerStatus.StopPending)
                        service.Stop();
                    service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
                catch { /* Si no se detiene a tiempo, se intentará de nuevo; no abortar la instalación aquí */ }
            }
        }

        public static void Uninstall()
        {
            RequireAdmin();
            Sc("stop " + AppInfo.ServiceName);
            Sc("delete " + AppInfo.ServiceName);
        }

        static void RequireAdmin()
        {
            using (var id = WindowsIdentity.GetCurrent())
                if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new InvalidOperationException("Ejecuta este comando como Administrador.");
        }

        static int Sc(string arguments)
        {
            var psi = new ProcessStartInfo("sc.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                if (p == null) throw new InvalidOperationException("No se pudo iniciar sc.exe.");
                Task<string> stdout = p.StandardOutput.ReadToEndAsync();
                Task<string> stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(30000))
                {
                    try { p.Kill(); } catch { }
                    try { p.WaitForExit(5000); } catch { }
                    throw new System.TimeoutException("sc.exe no respondió dentro de 30 segundos al ejecutar: " + arguments.Split(' ')[0]);
                }
                Task.WaitAll(stdout, stderr);
                if (!string.IsNullOrWhiteSpace(stdout.Result)) Console.Write(stdout.Result);
                if (!string.IsNullOrWhiteSpace(stderr.Result)) Console.Error.Write(stderr.Result);
                return p.ExitCode;
            }
        }
    }
}
