using System.Reflection;

// The version label the app shows (About, Settings, logs, crash
// reports, backups, the update check and the HTTP user agent).
// CI stamps it from a prerelease tag before building (v1.0.8-beta2 ->
// "1.0.8-beta2"), so a beta identifies as a beta; every other build
// keeps the plain version. AssemblyVersion / AssemblyFileVersion stay
// numeric (AssemblyInfo.cs).
[assembly: AssemblyInformationalVersion(UnbarWindows.BuildVersion.Label)]

namespace UnbarWindows
{
    internal static class BuildVersion
    {
        public const string Label = "1.0.8";
    }
}
