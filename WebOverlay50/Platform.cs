// SPT 5.0 build only. The library is Windows through and through (Win32, COM, WebView2),
// but the target framework is plain net10.0, so the platform analyzer has to be told.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]
