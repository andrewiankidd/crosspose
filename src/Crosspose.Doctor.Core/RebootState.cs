using Microsoft.Win32;

namespace Crosspose.Doctor.Core;

/// <summary>Whether Windows has a reboot queued, e.g. after enabling WSL or Windows container features.</summary>
public static class RebootState
{
    private static readonly string[] PendingKeys =
    {
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"
    };

    public static bool IsPending()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            foreach (var key in PendingKeys)
            {
                using var k = Registry.LocalMachine.OpenSubKey(key);
                if (k is not null) return true;
            }
        }
        catch (Exception)
        {
            return false;
        }
        return false;
    }
}
