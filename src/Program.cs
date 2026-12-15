using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PilotEdgeClearanceRecorder
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\PilotEdgeClearanceRecorder_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show(
                        "PilotEdge Clearance Recorder is already running in the system tray.",
                        "PilotEdge Clearance Recorder",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                bool showWindow = args != null && args.Any(a =>
                    string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "/show", StringComparison.OrdinalIgnoreCase));

                Application.Run(new TrayAppContext(startVisible: showWindow));
            }
        }
    }
}
