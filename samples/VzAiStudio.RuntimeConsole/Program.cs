using System;
using System.Text;
using VzAiStudio.RuntimeSamples;

namespace VzAiStudio.RuntimeConsole
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            return SampleHost.Run(args, Console.Out);
        }
    }
}
