using System.Reflection;

namespace SteamLZXTray;

internal static class AppInfo
{
    public static string Version =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";

    /// <summary>Set at build time: framework-dependent publishes define FRAMEWORK_DEPENDENT; everything else is self-contained.</summary>
    public static AppFlavor Flavor =>
#if FRAMEWORK_DEPENDENT
        AppFlavor.Framework;
#else
        AppFlavor.SelfContained;
#endif
}
