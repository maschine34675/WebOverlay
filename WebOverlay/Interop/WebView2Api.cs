using System;
using System.Runtime.InteropServices;

namespace WebOverlay.Interop
{
    /// <summary>
    /// Vtable slot numbers and signatures for the parts of WebView2 this library
    /// uses, taken from the official WebView2.h.
    ///
    /// The `_VtblGap` rule: the SDK's managed wrapper expresses inherited vtable
    /// slots with `_VtblGap` markers that Mono ignores, so that wrapper must
    /// never be used - calls would dispatch to the wrong function. Members of
    /// versioned interfaces (Controller2 and later) are reachable, but only via
    /// an explicit QueryInterface for that interface's IID plus an absolute slot
    /// counted through every inherited member in WebView2.h - and each such slot
    /// must be proven by an observable effect before it is trusted (see the
    /// slot comments below for how existing ones were proven).
    /// </summary>
    internal static class WebView2Api
    {
        public const int S_OK = 0;

        public static readonly Guid IID_EnvironmentCompleted = new Guid("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d");
        public static readonly Guid IID_ControllerCompleted = new Guid("6c4819f3-c9b7-4260-8127-c9f5bde7f68c");
        public static readonly Guid IID_AcceleratorKeyPressed = new Guid("b29c7e28-fa79-41a8-8e44-65811c76dcb2");
        public static readonly Guid IID_WebMessageReceived = new Guid("57213f19-00e6-49fa-8e07-898ea01ecbd2");
        public static readonly Guid IID_Controller2 = new Guid("c979903e-d4ca-4228-92eb-47ee3fa96eab");
        public static readonly Guid IID_ExecuteScriptCompleted = new Guid("49511172-cc67-4bca-9923-137112f4c4cc");
        public static readonly Guid IID_AddScriptCompleted = new Guid("b99369f3-9b11-47b5-bc6f-8e7895fcea17");
        public static readonly Guid IID_NavigationStarting = new Guid("9adbe429-f36d-432b-9ddc-f8881fbd76e3");
        public static readonly Guid IID_NavigationCompleted = new Guid("d33a35bf-1c49-4f98-93ab-006e0533fe1c");
        public static readonly Guid IID_ContentLoading = new Guid("364471e7-f2be-4910-bdba-d72077d51c4b");
        public static readonly Guid IID_SourceChanged = new Guid("3c067f9f-5388-4772-8b48-79f7ef1ab37c");
        public static readonly Guid IID_NewWindowRequested = new Guid("d4c185fe-c81c-4989-97af-2d3fa7ab5651");
        public static readonly Guid IID_PermissionRequested = new Guid("15e1c6a3-c72a-4df3-91d7-d097fbec6bfd");
        public static readonly Guid IID_ProcessFailed = new Guid("79e0aea4-990b-42d9-aa1d-0fcc2e5bc7f1");
        public static readonly Guid IID_Settings3 = new Guid("fdb5ab74-af33-4854-84f0-0a631deb5eba");
        public static readonly Guid IID_Settings4 = new Guid("cb56846c-4168-4d53-b04f-03b6d6796ff2");
        public static readonly Guid IID_Environment3 = new Guid("80a22ae3-be7c-4ce2-afe1-5a50056cdeeb");
        public static readonly Guid IID_WebView2_3 = new Guid("a0d6df20-3b92-416d-aa0c-437a9c727857");
        public static readonly Guid IID_WebView2_4 = new Guid("20d02d59-6df2-42dc-bd06-f98a694b1302");
        public static readonly Guid IID_DownloadStarting = new Guid("efedc989-c396-41ca-83f7-07f845a55724");
        public static readonly Guid IID_CompositionControllerCompleted = new Guid("02fab84b-1428-4fb7-ad45-1b2e64736184");
        public static readonly Guid IID_Controller = new Guid("4d00c0d1-9434-4eb6-8078-8697a560334f");
        public static readonly Guid IID_CursorChanged = new Guid("9da43ccc-26e1-4dad-b56c-d8961c94c571");
        public static readonly Guid IID_WebView2_14 = new Guid("6daa4f10-4a90-4753-8898-77c5df534165");
        public static readonly Guid IID_ServerCertificateErrorDetected = new Guid("969b3a26-d85e-4795-8199-fef57344da22");

        // ICoreWebView2Environment
        public const int Environment_CreateController = 3;

        // ICoreWebView2Environment3 - via QueryInterface(IID_Environment3).
        // Slots counted through Environment v1 (3-7) and Environment2 (8);
        // proven by the composition probe.
        public const int Environment3_CreateCompositionController = 9;

        // ICoreWebView2CompositionController - IUnknown-rooted (NOT derived
        // from ICoreWebView2Controller; the same object answers a QI for that
        // interface separately). Proven by the composition probe.
        public const int Composition_PutRootVisualTarget = 4;
        public const int Composition_SendMouseInput = 5;
        // get_Cursor sits between the proven pair: the header lists
        // SendPointerInput (6), get_Cursor (7), get_SystemCursorId (8), so
        // 7 is counted, not guessed - and proven by the cursor-image rows,
        // where it hands back the page's own image cursor, which no
        // neighbouring slot could. The handle belongs to the browser and is
        // only good for the moment it is read; see OverlayWindow.applyCursor.
        public const int Composition_GetCursor = 7;
        public const int Composition_GetSystemCursorId = 8;
        public const int Composition_AddCursorChanged = 9;

        // COREWEBVIEW2_MOUSE_EVENT_KIND mirrors the WM_MOUSE* message codes,
        // and COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS mirrors the MK_* flags in
        // wParam - the window procedure can forward both nearly verbatim.
        public const int MouseEventLeave = 0x02A3;

        // ICoreWebView2Controller
        public const int Controller_PutIsVisible = 4;
        public const int Controller_PutBounds = 6;
        public const int Controller_AddAcceleratorKeyPressed = 19;
        public const int Controller_NotifyParentWindowPositionChanged = 23;
        public const int Controller_Close = 24;
        public const int Controller_GetCoreWebView2 = 25;

        // ICoreWebView2Controller2 - only after QueryInterface(IID_Controller2).
        // Slot verified empirically: an opaque color visibly painted the view's
        // background and an alpha of 0 let the host window show through.
        public const int Controller2_PutDefaultBackgroundColor = 27;

        // ICoreWebView2
        public const int WebView_GetSettings = 3;
        public const int WebView_GetSource = 4;
        public const int WebView_Navigate = 5;
        public const int WebView_NavigateToString = 6;
        public const int WebView_AddNavigationStarting = 7;
        // add_ContentLoading and add_SourceChanged follow the
        // NavigationStarting pair (7/8) in WebView2.idl and precede
        // HistoryChanged (13/14) and the verified NavigationCompleted (15).
        public const int WebView_AddContentLoading = 9;
        public const int WebView_AddSourceChanged = 11;
        public const int WebView_AddNavigationCompleted = 15;
        // Anchored between the verified NavigationCompleted pair (15/16) and
        // ScriptDialogOpening (21); same handler and args as NavigationStarting.
        public const int WebView_AddFrameNavigationStarting = 17;
        public const int WebView_AddPermissionRequested = 23;
        public const int WebView_AddProcessFailed = 25;
        // Same shape as ExecuteScript - script plus a completion handler -
        // and, like it, a v1 member needing no QueryInterface.
        public const int WebView_AddScriptToExecuteOnDocumentCreated = 27;
        public const int WebView_ExecuteScript = 29;
        public const int WebView_PostWebMessageAsJson = 32;
        public const int WebView_PostWebMessageAsString = 33;
        public const int WebView_AddWebMessageReceived = 34;
        public const int WebView_AddNewWindowRequested = 44;
        public const int WebView_OpenDevToolsWindow = 51;

        // ICoreWebView2Settings
        public const int Settings_PutAreDefaultScriptDialogsEnabled = 8;
        public const int Settings_PutIsWebMessageEnabled = 6;
        public const int Settings_PutIsStatusBarEnabled = 10;
        public const int Settings_PutAreDevToolsEnabled = 12;
        public const int Settings_PutAreDefaultContextMenusEnabled = 14;
        public const int Settings_PutAreHostObjectsAllowed = 16;

        // ICoreWebView2Settings3/4 - only after QueryInterface, see the header
        // rule above. Slots counted through Settings v1 (3-20) and Settings2's
        // UserAgent pair (21-22), confirmed against the C-style vtbl listing.
        public const int Settings3_PutAreBrowserAcceleratorKeysEnabled = 24;
        public const int Settings4_PutIsPasswordAutosaveEnabled = 26;
        public const int Settings4_PutIsGeneralAutofillEnabled = 28;

        // ICoreWebView2_3 - only after QueryInterface(IID_WebView2_3). Slot
        // counted through ICoreWebView2 (3-60) and ICoreWebView2_2 (61-67);
        // proven by the probe, where a page served from a mapped folder
        // rendered and reported the mapped origin.
        public const int WebView2_3_SetVirtualHostNameToFolderMapping = 71;

        // COREWEBVIEW2_HOST_RESOURCE_ACCESS_KIND. The table is WebView2.idl's
        // own, in the SDK package (1.0.3485.44, lines 629-632):
        //
        //   access context                          DENY  ALLOW  DENY_CORS
        //   from DOM - src of img, script, iframe   deny  allow  allow
        //   from script - fetch or XHR              deny  allow  deny
        //
        // So DENY_CORS refuses anything subject to a CORS check - fetch, XHR
        // and web fonts, which are fetched in CORS mode by specification -
        // while ordinary sub-resource loads still pass. ALLOW is what a server
        // answering "Access-Control-Allow-Origin: *" would be.
        //
        // DENY_CORS is the default here rather than DENY because an inline
        // LoadHtml page has an opaque origin and would be cross-origin to its
        // own mapped assets. That reasoning is measured, not assumed - see the
        // vhost-cors rows in docs/FAULT-TESTS.md.
        public const int HostResourceAccessDeny = 0;
        public const int HostResourceAccessAllow = 1;
        public const int HostResourceAccessDenyCors = 2;

        // ICoreWebView2AcceleratorKeyPressedEventArgs
        public const int KeyArgs_GetKeyEventKind = 3;
        public const int KeyArgs_GetVirtualKey = 4;
        public const int KeyArgs_PutHandled = 8;

        // ICoreWebView2WebMessageReceivedEventArgs
        public const int MessageArgs_GetSource = 3;
        public const int MessageArgs_TryGetWebMessageAsString = 5;

        // ICoreWebView2NavigationStartingEventArgs
        public const int NavArgs_GetUri = 3;
        public const int NavArgs_PutCancel = 8;
        // Uri, IsUserInitiated, IsRedirected, RequestHeaders, get_Cancel,
        // put_Cancel, NavigationId -> 3..9 (WebView2.idl, confirmed against
        // the SDK metadata's Raw interface member order). Proven by the
        // nav-id probe rows: ids read here reappear on the matching
        // completions, which no wrong slot could produce.
        public const int NavArgs_GetNavigationId = 9;

        // ICoreWebView2NavigationCompletedEventArgs
        public const int NavCompletedArgs_GetIsSuccess = 3;
        public const int NavCompletedArgs_GetWebErrorStatus = 4;
        // COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_ABORTED: what the browser
        // reports for a navigation it ended without a document (measured: an
        // answer without content, a download that was not taken, a navigation
        // the page stopped, one the next call replaced).
        public const int WebErrorStatus_ConnectionAborted = 9;
        // IsSuccess, WebErrorStatus, NavigationId -> 3, 4, 5. Slot 5 was
        // first hand-measured during v1.8.1 (sequential ids; FAULT-TESTS
        // row 43) and is now exercised every run by the nav-id rows.
        public const int NavCompletedArgs_GetNavigationId = 5;

        // ICoreWebView2ContentLoadingEventArgs: IsErrorPage, NavigationId.
        public const int ContentLoadingArgs_GetIsErrorPage = 3;
        public const int ContentLoadingArgs_GetNavigationId = 4;

        // ICoreWebView2SourceChangedEventArgs: IsNewDocument.
        public const int SourceChangedArgs_GetIsNewDocument = 3;

        // ICoreWebView2_4 - only after QueryInterface(IID_WebView2_4).
        // ICoreWebView2 fills 3-60, _2 61-67, _3 68-72 (anchored by the proven
        // SetVirtualHostNameToFolderMapping = 71); _4 then holds FrameCreated
        // add/remove at 73/74 and add_DownloadStarting at 75. The SDK
        // metadata's _VtblGap1_70 on ICoreWebView2_4 says the same: seventy
        // inherited members before its own. Proven by the downloads probe
        // rows - a blocked download is an observable effect no wrong slot
        // could fake.
        public const int WebView2_4_AddDownloadStarting = 75;

        // ICoreWebView2DownloadStartingEventArgs: DownloadOperation, Cancel
        // (get/put), ResultFilePath (get/put), Handled (get/put), GetDeferral
        // -> 3..10.
        public const int DownloadArgs_GetDownloadOperation = 3;
        public const int DownloadArgs_PutCancel = 5;
        public const int DownloadArgs_PutHandled = 9;

        // ICoreWebView2DownloadOperation: six event add/removes fill 3-8,
        // then get_Uri at 9. Only read best-effort, for the warning's sake.
        public const int DownloadOp_GetUri = 9;

        // ICoreWebView2_14 - only after QueryInterface(IID_WebView2_14). The
        // absolute slot is the index in the C-style vtbl of WebView2.h
        // (1.0.3485.44, ICoreWebView2_14Vtbl, 0-based, counted through every
        // inherited member: the vtbl lists 106 entries before its own first,
        // _4's add_DownloadStarting being 75 in the same listing), so
        // add_ServerCertificateErrorDetected is 106 (remove 107,
        // ClearServerCertificateErrorActions 108, which is not used). Proven
        // by the cert-accept rows: a page on a server with a self-signed
        // certificate loads only because a handler added here ran and
        // answered, which no wrong slot could produce.
        public const int WebView2_14_AddServerCertificateErrorDetected = 106;

        // ICoreWebView2ServerCertificateErrorDetectedEventArgs: ErrorStatus,
        // RequestUri, ServerCertificate, Action (get, put), GetDeferral ->
        // 3..8. Used: 3, 4, 5 and 7; each is proven by what the handler then
        // does (the status is logged and must be a certificate status, the
        // URI picks the authority, the certificate's hash decides the pin,
        // the action lets the page through).
        public const int CertErrorArgs_GetErrorStatus = 3;
        public const int CertErrorArgs_GetRequestUri = 4;
        public const int CertErrorArgs_GetServerCertificate = 5;
        public const int CertErrorArgs_PutAction = 7;

        // COREWEBVIEW2_SERVER_CERTIFICATE_ERROR_ACTION
        public const int CertificateActionAlwaysAllow = 0;
        public const int CertificateActionCancel = 1;

        // ICoreWebView2Certificate: get_Subject, get_Issuer, get_ValidFrom,
        // get_ValidTo, get_DerEncodedSerialNumber, get_DisplayName -> 3..8,
        // then ToPemEncoding at 9. The pin is the hash of the DER bytes
        // inside that PEM text; a pin the probe computed from the same
        // certificate matches only if this slot returned the certificate.
        public const int Certificate_ToPemEncoding = 9;

        // ICoreWebView2NewWindowRequestedEventArgs
        public const int NewWindowArgs_PutHandled = 6;

        // ICoreWebView2PermissionRequestedEventArgs
        public const int PermissionArgs_PutState = 7;
        public const int PermissionStateDeny = 2;

        // ICoreWebView2ProcessFailedEventArgs
        public const int ProcessFailedArgs_GetKind = 3;
        public const int ProcessFailedKindBrowserExited = 0;
        public const int ProcessFailedKindRenderExited = 1;
        public const int ProcessFailedKindRenderUnresponsive = 2;

        public const int KeyEventKindKeyDown = 0;
        public const int KeyEventKindSystemKeyDown = 2;

        /// <summary>Binds a vtable slot of a COM object to a callable delegate.</summary>
        public static T Method<T>(IntPtr comObject, int slot) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comObject);
            IntPtr function = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(function, typeof(T)) as T;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int CreateControllerDelegate(IntPtr self, IntPtr parentWindow, IntPtr handler);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int PutBoolDelegate(IntPtr self, int value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int PutBoundsDelegate(IntPtr self, RECT bounds);

        /// <summary>
        /// COREWEBVIEW2_COLOR is four bytes {A,R,G,B} passed by value, which on
        /// x64 travels as the little-endian integer A | R&lt;&lt;8 | G&lt;&lt;16 | B&lt;&lt;24.
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int PutColorDelegate(IntPtr self, uint color);

        /// <summary>
        /// POINT by value is one 8-byte register on x64: packed as a long with
        /// x in the low and y in the high half. Proven by the probe's clicks.
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int SendMouseInputDelegate(IntPtr self, int eventKind, int virtualKeys, uint mouseData, long point);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int PutPointerDelegate(IntPtr self, IntPtr value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int GetPointerDelegate(IntPtr self, out IntPtr value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int StringDelegate(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int ExecuteScriptDelegate(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string script, IntPtr handler);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int SetVirtualHostMappingDelegate(IntPtr self,
            [MarshalAs(UnmanagedType.LPWStr)] string hostName,
            [MarshalAs(UnmanagedType.LPWStr)] string folderPath,
            int accessKind);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int AddEventDelegate(IntPtr self, IntPtr handler, out long token);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int GetIntDelegate(IntPtr self, out int value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int GetUIntDelegate(IntPtr self, out uint value);

        // NavigationId is UINT64; the narrower out-writes above must not be
        // used for it on x64.
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int GetULongDelegate(IntPtr self, out ulong value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int NoArgsDelegate(IntPtr self);

        [DllImport("WebView2Loader.dll", CharSet = CharSet.Unicode)]
        public static extern int CreateCoreWebView2EnvironmentWithOptions(
            string browserExecutableFolder,
            string userDataFolder,
            IntPtr environmentOptions,
            IntPtr handler);

        [DllImport("WebView2Loader.dll", CharSet = CharSet.Unicode)]
        public static extern int GetAvailableCoreWebView2BrowserVersionString(
            string browserExecutableFolder,
            out IntPtr versionInfo);
    }
}
