using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace WinIfList
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        private static void EnableDpiAwareness()
        {
            try
            {
                // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
                if (SetProcessDpiAwarenessContext(new IntPtr(-4)))
                {
                    return;
                }
            }
            catch
            {
                // Fallback on older builds
            }

            try
            {
                SetProcessDPIAware();
            }
            catch
            {
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            EnableDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args != null && args.Length >= 1 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
            {
                string outFile = args.Length >= 2 ? args[1] : null;
                return RunSelfTestMode(outFile);
            }

            Application.Run(new MainForm());
            return 0;
        }

        private static int RunSelfTestMode(string outFile)
        {
            StringBuilder fullReport = new StringBuilder();
            bool allPassed = true;

            try
            {
                string collectorReport;
                bool collectorOk = NetworkCollector.RunSelfTest(out collectorReport);
                fullReport.AppendLine("=== Synthetic Collector Self-Test ===");
                fullReport.AppendLine(collectorReport);
                if (!collectorOk)
                {
                    allPassed = false;
                }

                string pingReport;
                bool pingOk = PingDialog.RunSelfTest(out pingReport);
                fullReport.AppendLine("=== PingDialog Self-Test ===");
                fullReport.AppendLine(pingReport);
                if (!pingOk)
                {
                    allPassed = false;
                }

                using (MainForm form = new MainForm())
                {
                    form.ShowInTaskbar = false;
                    form.Opacity = 0;
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new System.Drawing.Point(-32000, -32000);
                    form.Show();
                    Application.DoEvents();

                    string smokeReport;
                    bool smokeOk = form.VerifySmokeState(out smokeReport);
                    fullReport.AppendLine("=== Live MainForm Smoke Test ===");
                    fullReport.AppendLine(smokeReport);
                    if (!smokeOk)
                    {
                        allPassed = false;
                    }
                    form.Close();
                }
            }
            catch (Exception ex)
            {
                allPassed = false;
                fullReport.AppendLine("FATAL EXCEPTION: " + ex);
            }

            fullReport.AppendLine(allPassed ? "OVERALL: PASS" : "OVERALL: FAIL");

            if (!string.IsNullOrEmpty(outFile))
            {
                File.WriteAllText(outFile, fullReport.ToString(), new UTF8Encoding(false));
            }

            return allPassed ? 0 : 1;
        }
    }
}
