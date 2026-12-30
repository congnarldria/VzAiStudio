using System;
using System.Windows.Forms;
using VzAiStudio.RuntimeSamples;

namespace VzAiStudio.RuntimeViewer
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                Console.OutputEncoding = System.Text.Encoding.UTF8;
                return SampleHost.Run(args, Console.Out);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }
    }
}
