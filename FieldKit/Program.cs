using System.Runtime.CompilerServices;
using FieldKit.Services;

namespace FieldKit;

/// <summary>
/// Entry point. Before any WPF code loads, a single-file release restarts itself
/// once so the .NET host unpacks its native DLLs under the kit folder instead of
/// %TEMP%\.net. See <see cref="RuntimeFolder"/>.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (RuntimeFolder.TryRelaunch(args, out var exitCode))
            return exitCode;
        return RunApp();
    }

    // Kept out of Main so starting the relaunch never loads WPF or its native
    // libraries in the first process.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApp()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
