using System.Windows;
using Crosspose.Core.Configuration;

namespace Crosspose.Doctor.Gui;

public partial class App : Application
{
    /// <summary>
    /// When true, Doctor runs all fixes silently then closes — used when launched by
    /// Crosspose.Gui after 'up' to auto-configure portproxy rules without user interaction.
    /// </summary>
    public static bool AutoFixMode { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Checks and most fixes run as the user; port proxy, firewall and service fixes report that they need Administrator.
        if (!AppDataLocator.IsRunningElevated)
            System.Diagnostics.Trace.TraceWarning("event=doctor.gui.not_elevated Port proxy, firewall and service fixes need Administrator.");

        Crosspose.Ui.GuiSnapshot.Attach(this, e.Args);

        foreach (var arg in e.Args)
        {
            if (arg.Equals("--auto-fix", StringComparison.OrdinalIgnoreCase))
            {
                AutoFixMode = true;
            }
        }
    }
}

