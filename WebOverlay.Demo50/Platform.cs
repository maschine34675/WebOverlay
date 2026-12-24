// SPT 5.0 build only. The demo calls a Windows-only library, but the target framework is plain
// net10.0, so the platform analyzer has to be told.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]
