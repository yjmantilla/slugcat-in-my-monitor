using System;
using System.IO;

namespace RainWorldDesktopPet
{
    internal static class Program
    {
        private static readonly string ErrorLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SlugcatInMyMonitor", "errors.log");

        private static int Main(string[] args) => SlugcatLinux.Cli.Run(args);

        public static void LogException(Exception exception)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath));
                File.AppendAllText(ErrorLogPath, DateTime.Now.ToString("u") + Environment.NewLine + exception + Environment.NewLine + Environment.NewLine);
            }
            catch (Exception)
            {
            }
        }
    }
}
