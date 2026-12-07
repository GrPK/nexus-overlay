using System;
using System.Runtime.InteropServices;

namespace Nexus.Overlay.WebView2;

/// <summary>
/// Single export from <c>WebView2Loader.dll</c> we consume. Everything else
/// is reached through COM vtables on the returned interface pointers.
/// </summary>
internal static unsafe class WebView2Native
{
    [DllImport("WebView2Loader.dll", CharSet = CharSet.Unicode)]
    public static extern int CreateCoreWebView2EnvironmentWithOptions(
        char* browserExecutableFolder,
        char* userDataFolder,
        IntPtr environmentOptions,
        IntPtr environmentCreatedHandler);

    // versionInfo is CoTaskMemAlloc'd by the loader; free with FreeCoTaskMem.
    [DllImport("WebView2Loader.dll", CharSet = CharSet.Unicode)]
    public static extern int GetAvailableCoreWebView2BrowserVersionString(
        char* browserExecutableFolder,
        out IntPtr versionInfo);

    // ===================== IIDs =====================
    // From WebView2.idl. Kept centralized so the slot map in WebView2Vtable
    // and the GUIDs here move in lockstep when we bump SDK versions.

    public static readonly Guid IID_IUnknown =
        new("00000000-0000-0000-C000-000000000046");

    public static readonly Guid IID_ICoreWebView2EnvironmentOptions =
        new("2fde08a8-1e9a-4766-8c05-95a9ceb9d1c5");

    public static readonly Guid IID_ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler =
        new("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d");

    public static readonly Guid IID_ICoreWebView2Environment =
        new("b96d755e-0319-4e92-a296-23436f46a1fc");

    public static readonly Guid IID_ICoreWebView2CreateCoreWebView2ControllerCompletedHandler =
        new("6c4819f3-c9b7-4260-8127-c9f5bde7f68c");

    public static readonly Guid IID_ICoreWebView2Controller =
        new("4d00c0d1-9434-4eb6-8078-8697a560334f");

    public static readonly Guid IID_ICoreWebView2 =
        new("76eceacb-0462-4d94-ac83-423a6793775e");

    public static readonly Guid IID_ICoreWebView2Settings =
        new("e562e4f0-d7fa-43ac-8d71-c05150499f00");

    public static readonly Guid IID_ICoreWebView2Settings3 =
        new("fdb5ab74-af33-4854-84f0-0a631deb5eba");

    public static readonly Guid IID_ICoreWebView2Settings4 =
        new("cb56846c-4168-4d53-b04f-03b6d6796ff2");

    public static readonly Guid IID_ICoreWebView2Settings6 =
        new("11cb3acd-9bc8-43b8-83bf-f40753714f87");

    // ICoreWebView2Settings9 (extends Settings8). Adds
    // IsNonClientRegionSupportEnabled: CSS `app-region: drag` regions in the
    // page forward mouse events to the host's WM_NCHITTEST, enabling a custom
    // title bar (no system caption, draggable top strip + DWM-painted
    // min/max/close) inside a WebView2 child window.
    public static readonly Guid IID_ICoreWebView2Settings9 =
        new("0528a73b-e92d-49f4-927a-e547dddaa37d");

    public static readonly Guid IID_ICoreWebView2WebMessageReceivedEventHandler =
        new("57213f19-00e6-49fa-8e07-898ea01ecbd2");

    public static readonly Guid IID_ICoreWebView2WebMessageReceivedEventArgs =
        new("0f99a40c-e962-4207-9e92-e3d542eff849");

    // postMessageWithAdditionalObjects support (SDK 1.0.1518.46+): args2
    // exposes the passed DOM objects; File entries surface their real disk
    // path - the only way a web drop can become a path reference.
    public static readonly Guid IID_ICoreWebView2WebMessageReceivedEventArgs2 =
        new("06fc7ab7-c90c-4297-9389-33ca01cf6d5e");

    public static readonly Guid IID_ICoreWebView2ObjectCollectionView =
        new("0f36fd87-4f69-4415-98da-888f89fb9a33");

    public static readonly Guid IID_ICoreWebView2File =
        new("f2c19559-6bc1-4583-a757-90021be9afec");

    public static readonly Guid IID_ICoreWebView2NavigationCompletedEventHandler =
        new("d33a35bf-1c49-4f98-93ab-006e0533fe1c");

    public static readonly Guid IID_ICoreWebView2ExecuteScriptCompletedHandler =
        new("49511172-cc67-4bca-9923-137112f4c4cc");

    public static readonly Guid IID_ICoreWebView2CallDevToolsProtocolMethodCompletedHandler =
        new("5c4889f0-5ef6-4c5a-952c-d8f1b92d0574");

    public static readonly Guid IID_ICoreWebView2NavigationCompletedEventArgs =
        new("30d68b7d-20d9-4752-a9ca-ec8448fbb5c1");

    public static readonly Guid IID_ICoreWebView2ProcessFailedEventHandler =
        new("79e0aea4-990b-42d9-aa1d-0fcc2e5bc7f1");

    public static readonly Guid IID_ICoreWebView2ProcessFailedEventArgs =
        new("8155a9a4-1474-4a86-8cae-151b0fa6b8ca");

    public static readonly Guid IID_ICoreWebView2NavigationStartingEventHandler =
        new("9adbe429-f36d-432b-9ddc-f8881fbd76e3");

    public static readonly Guid IID_ICoreWebView2NavigationStartingEventArgs =
        new("5b495469-e119-438a-9b18-7604f25f2e49");

    public static readonly Guid IID_ICoreWebView2NewWindowRequestedEventHandler =
        new("d4c185fe-c81c-4989-97af-2d3fa7ab5651");

    public static readonly Guid IID_ICoreWebView2NewWindowRequestedEventArgs =
        new("34acb11c-fc37-4418-9132-f9c21d1eafb9");

    public static readonly Guid IID_ICoreWebView2PermissionRequestedEventHandler =
        new("15e1c6a3-c72a-4df3-91d7-d097fbec6bfd");

    public static readonly Guid IID_ICoreWebView2PermissionRequestedEventArgs =
        new("973ae2ef-ff18-4894-8fb2-3c758f046810");

    public static readonly Guid IID_ICoreWebView2_4 =
        new("20d02d59-6df2-42dc-bd06-f98a694b1302");

    public static readonly Guid IID_ICoreWebView2TrySuspendCompletedHandler =
        new("00f206a7-9d17-4605-91f6-4e8e4de192e3");

    public static readonly Guid IID_ICoreWebView2SetPermissionStateCompletedHandler =
        new("fc77fb30-9c9e-4076-b8c7-7644a703ca1b");

    public static readonly Guid IID_ICoreWebView2DownloadStartingEventHandler =
        new("efedc989-c396-41ca-83f7-07f845a55724");

    // ===================== HRESULTs =====================

    public const int S_OK = 0;
    // HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND): what both loader entry points
    // return when no WebView2 Runtime (and no Edge) is registered.
    public const int E_FILE_NOT_FOUND = unchecked((int)0x80070002);
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_POINTER = unchecked((int)0x80004003);

    public static bool Failed(int hr) => hr < 0;
    public static bool Succeeded(int hr) => hr >= 0;
}
