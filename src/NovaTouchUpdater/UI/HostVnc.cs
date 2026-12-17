using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace NovaTouchUpdater;

internal static class HostVnc
{
    internal static string FindViewer(Func<string, bool> exists)
    {
        string[] roots = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
        foreach (string viewer in new[] { @"TightVNC\tvnviewer.exe", @"RealVNC\VNC Viewer\vncviewer.exe" })
        {
            foreach (string root in roots.Where(Path.IsPathFullyQualified))
            {
                string path = Path.Combine(root, viewer);
                if (exists(path)) return path;
            }
        }
        throw new FileNotFoundException("Weder TightVNC Viewer noch RealVNC Viewer wurde in den Programmordnern gefunden.");
    }

    internal static ProcessStartInfo CreateStartInfo(string viewer, string host)
    {
        string target;
        try { target = WinRmClientSetup.ValidateHost(host); }
        catch (ArgumentException) { throw new ArgumentException("Für VNC ist ein gültiger Hostname oder eine IP-Adresse erforderlich."); }
        if (IPAddress.TryParse(target, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6)
            target = $"[{address}]";
        var start = new ProcessStartInfo(viewer) { UseShellExecute = false };
        start.ArgumentList.Add(target);
        return start;
    }

    internal static void Open(string host)
    {
        using var process = Process.Start(CreateStartInfo(FindViewer(File.Exists), host));
    }
}
