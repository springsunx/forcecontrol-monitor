using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

internal static class SetupLauncher
{
    private static int Main(string[] args)
    {
        string folder = null;
        try
        {
            using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("CemsSetup.zip"))
            using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
            {
                if (args.Length == 1 && args[0] == "--verify-payload")
                {
                    using (var sha = SHA256.Create())
                        foreach (var file in zip.Entries)
                            using (var stream = file.Open())
                                Console.WriteLine(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") + "  " + file.Name);
                    return 0;
                }
                if (args.Length != 0) throw new ArgumentException("Unexpected installer arguments.");
                folder = Path.Combine(Path.GetTempPath(), "CemsSetup-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                foreach (var file in zip.Entries)
                {
                    if (file.Name != file.FullName || file.Name.Length == 0) throw new InvalidDataException("Invalid installer entry.");
                    file.ExtractToFile(Path.Combine(folder, file.Name));
                }
            }
            const string shell = @"WindowsPowerShell\v1.0\powershell.exe";
            var powershell = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot"), "Sysnative", shell);
            if (!File.Exists(powershell)) powershell = Path.Combine(Environment.SystemDirectory, shell);
            var script = Path.Combine(folder, "Install-CEMS.ps1");
            var start = new ProcessStartInfo(powershell, "-NoLogo -NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -HoldWindow")
            {
                WorkingDirectory = folder,
                UseShellExecute = false
            };
            using (var installer = Process.Start(start))
            {
                installer.WaitForExit();
                return installer.ExitCode;
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            return 1;
        }
        finally
        {
            if (folder != null && Directory.Exists(folder))
            {
                foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
                Directory.Delete(folder);
            }
        }
    }
}
