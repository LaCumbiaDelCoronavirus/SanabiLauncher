using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SS14.Launcher.Bootstrap
{
    internal static partial class Program
    {
        public static void Main(string[] args)
        {
            UnfuckDotnetRoot();

            var path = AppContext.BaseDirectory;
            var ourDir = Path.GetDirectoryName(path)!;
            Debug.Assert(ourDir != null);

            var architecture = "x64";
            if (RuntimeInformation.OSArchitecture == Architecture.Arm64
                && Directory.Exists(Path.Combine(ourDir, "dotnet_arm64")))
            {
                architecture = "arm64";
            }

            var dotnetDir = Path.Combine(ourDir, $"dotnet_{architecture}");
            var exeDir = Path.Combine(ourDir, $"bin_{architecture}");

            // Usually means the exe was run from inside the zip, or the zip was only partly extracted.
            // Without this check the launcher just silently fails to appear.
            if (!File.Exists(Path.Combine(dotnetDir, "dotnet.exe"))
                || !File.Exists(Path.Combine(exeDir, "SS14.Launcher.exe")))
            {
                MessageBox(
                    0,
                    "Some launcher files are missing.\n\nExtract the whole zip into a folder (right-click > "
                    + "Extract All), then run SanabiLauncher.exe from that folder. If files keep disappearing, "
                    + "check your antivirus quarantine.",
                    "SanabiLauncher",
                    MessageBoxIconError);
                return;
            }

            Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnetDir);
            if (Array.IndexOf(args, "--debug") == -1)
            {
                Process.Start(new ProcessStartInfo(Path.Combine(exeDir, "SS14.Launcher.exe")));
            }
            else
            {
                AllocConsole();

                Console.WriteLine("Console yourself some, uhhh");

                var process = Process.Start(
                    Path.Combine(dotnetDir, "dotnet.exe"),
                    [Path.Combine(exeDir, "SS14.Launcher.dll")]);

                process.WaitForExit();
                Console.WriteLine("Press enter to exit");
                Console.ReadLine();
            }
        }

        private static void UnfuckDotnetRoot()
        {
            //
            // We ship a simple console.bat script that runs the game with cmd prompt logging,
            // in a worst-case of needing logging.
            //
            // Well it turns out I dared copy paste "SETX" from StackOverflow instead of "SET".
            // The former permanently alters the user's registry to set the environment variable
            //
            // WHY THE FUCK IS THAT SO EASY TO DO???
            // AND WHY ARE PEOPLE ON STACKOVERFLOW POSTING SOMETHING SO DANGEROUS WITHOUT ASTERISK???
            //
            // Anyways, we have to fix our goddamn mess now. Ugh.
            // Try to clear that registry key if somebody previously ran console.bat and it corrupted their system.
            //

            try
            {
                using var envKey = Registry.CurrentUser.OpenSubKey("Environment", true);
                var val = envKey?.GetValue("DOTNET_ROOT");
                if (val is not string s)
                    return;

                if (!s.Contains("Space Station 14") && !s.Contains("SS14.Launcher"))
                    return;

                envKey.DeleteValue("DOTNET_ROOT");
            }
            catch (Exception e)
            {
                Console.WriteLine($"Error while trying to fix DOTNET_ROOT env var: {e}");
            }
        }

        [LibraryImport("KERNEL32.dll")]
        private static partial int AllocConsole();

        private const uint MessageBoxIconError = 0x10;

        [LibraryImport("USER32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int MessageBox(nint window, string text, string caption, uint type);
    }
}
