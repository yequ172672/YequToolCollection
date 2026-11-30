using System.IO;
using YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.Maintenance;

internal sealed record LaunchOptions(string Profile, bool Background, Activation Request)
{
    internal static string DefaultProfile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YequToolCollection");

    public bool ExplicitProfile { get; private init; }
    public string? InstallDirectory { get; private init; }
    public bool Install { get; private init; }
    public bool Update { get; private init; }
    public bool Uninstall { get; private init; }
    public bool Quiet { get; private init; }
    public bool NoInstall { get; private init; }
    public bool PurgeProfile { get; private init; }
    public bool RunnerChild { get; private init; }
    public bool RunnerMaintenance { get; private init; }

    public bool ShouldInstall => !Uninstall && Request.Kind != "Shutdown" &&
        (Install || (!ExplicitProfile && !NoInstall));

    public static LaunchOptions Parse(string[] args, string? executablePath = null)
    {
        var options = new LaunchOptions(DefaultProfile, false, new("OpenSettings"))
        {
            Uninstall = string.Equals(Path.GetFileName(executablePath), SelfInstaller.Uninstaller,
                StringComparison.OrdinalIgnoreCase)
        };
        for (int i = 0; i < args.Length; i++)
        {
            string ReadPath()
            {
                if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing path for {args[i]}.");
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[++i]));
            }

            switch (args[i])
            {
                case "--profile": options = options with { Profile = ReadPath(), ExplicitProfile = true }; break;
                case "--install-dir": options = options with { InstallDirectory = ReadPath() }; break;
                case "--install": options = options with { Install = true }; break;
                case "--update": options = options with { Update = true }; break;
                case "--uninstall": options = options with { Uninstall = true }; break;
                case "--quiet": options = options with { Quiet = true }; break;
                case "--no-install": options = options with { NoInstall = true }; break;
                case "--purge-profile": options = options with { PurgeProfile = true }; break;
                case "--background": options = options with { Background = true }; break;
                case "--runner-child": options = options with { RunnerChild = true }; break;
                case "--runner-maintenance": options = options with { RunnerMaintenance = true }; break;
                case "--shutdown": options = options with { Request = new("Shutdown") }; break;
                case "--settings": options = options with { Request = new("OpenSettings") }; break;
                case "--about": options = options with { Request = new("OpenSettings", Command: "about") }; break;
                case "--activate" when i + 2 < args.Length:
                    options = options with { Request = new("ActivateModule", args[++i], args[++i]) };
                    break;
                default: throw new ArgumentException($"Unknown or incomplete argument {args[i]}.");
            }
        }
        if (options.Uninstall && (options.Install || options.Update))
            throw new ArgumentException("--uninstall cannot be combined with --install or --update.");
        if (options.RunnerChild && (!options.NoInstall || !options.Background || !options.ExplicitProfile ||
            options.Uninstall || options.Install || options.Update || options.RunnerMaintenance))
            throw new ArgumentException("A supervised Host requires an explicit profile and background startup.");
        return options;
    }
}
