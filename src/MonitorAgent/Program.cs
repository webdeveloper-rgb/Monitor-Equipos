using System;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using MonitorAgent.Api;
using MonitorAgent.Cli;
using MonitorAgent.Collectors;
using MonitorAgent.Infrastructure;
using MonitorAgent.Service;
using Newtonsoft.Json;

namespace MonitorAgent
{
    static class Program
    {
        static int Main(string[] args)
        {
            // Limpieza de versiones anteriores que incluían smartctl (ya no se usa).
            try
            {
                var appDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName) ?? "";
                var smartctlPath = Path.Combine(appDir, "smartctl.exe");
                if (File.Exists(smartctlPath)) File.Delete(smartctlPath);

                // Eliminar la carpeta de smartmontools si quedó de instalaciones anteriores.
                var smartmontoolsDir = @"C:\Program Files\smartmontools";
                if (Directory.Exists(smartmontoolsDir))
                    Directory.Delete(smartmontoolsDir, true);
            }
            catch { }
            ApiClient.EnableModernTls();

            // Arrancado por el Service Control Manager
            if (args.Length == 0 && !Environment.UserInteractive)
            {
                ServiceBase.Run(new AgentService());
                return 0;
            }

            var opts = CommandLine.Parse(args);
            try
            {
                if (opts.ContainsKey("install")) { ServiceSetup.Install(opts); return 0; }
                if (opts.ContainsKey("uninstall")) { ServiceSetup.Uninstall(); return 0; }
                if (opts.ContainsKey("dump")) return Dump();
                if (opts.ContainsKey("once")) { new AgentWorker().RunOnce(); return 0; }
                if (opts.ContainsKey("console")) return RunConsole();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }

            Console.WriteLine(CommandLine.Help);
            return 0;
        }

        static int Dump()
        {
            var state = AgentState.Load();
            var context = new CollectorContext(AgentConfig.Load(), state, DateTime.UtcNow);
            var report = ReportBuilder.CreateDefault().Build(state, context);
            Console.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented, JsonDefaults.Settings));
            return 0;
        }

        static int RunConsole()
        {
            var worker = new AgentWorker();
            worker.Start(1);
            Console.WriteLine("Ejecutando. Pulsa Enter para salir.");
            Console.ReadLine();
            worker.Stop();
            return 0;
        }
    }
}