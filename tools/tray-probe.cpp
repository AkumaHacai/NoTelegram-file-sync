// Isolate the Windows notification area from WinUI and managed marshalling.
// This test uses a hidden window and removes only its own disposable icon.
#define UNICODE
#define _UNICODE
#include <windows.h>
#include <shellapi.h>
#include <cstdio>

int wmain(int argc, wchar_t** argv) {
    HWND bar = FindWindowW(L"Shell_TrayWnd", nullptr);
    HWND area = bar ? FindWindowExW(bar, nullptr, L"TrayNotifyWnd", nullptr) : nullptr;
    DWORD_PTR reply{};
    const bool ready = bar && SendMessageTimeoutW(bar, WM_NULL, 0, 0, SMTO_ABORTIFHUNG, 2000, &reply);
    std::printf("Native tray desktop=%d taskbar=%d visible=%d responsive=%d area=%d monitors=%d remote=%d\n",
                int(GetShellWindow() != nullptr), int(bar != nullptr), int(IsWindowVisible(bar) != 0),
                int(ready), int(area != nullptr), GetSystemMetrics(SM_CMONITORS), GetSystemMetrics(SM_REMOTESESSION));
    HWND owner = CreateWindowExW(0, L"STATIC", L"NoTFS tray test", WS_OVERLAPPED,
                                 0, 0, 0, 0, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!owner || argc != 2) return 2;
    NOTIFYICONDATAW data{};
    data.cbSize = sizeof(data);
    data.hWnd = owner;
    data.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP;
    data.uCallbackMessage = WM_APP + 91;
    wcscpy_s(data.szTip, L"NoTFS test");
    int passed = 0;
    int unavailable = 0;
    for (UINT id = 1; id <= 2; ++id) {
        data.uID = id;
        data.hIcon = id == 1 ? LoadIconW(nullptr, IDI_APPLICATION)
                             : static_cast<HICON>(LoadImageW(nullptr, argv[1], IMAGE_ICON, 0, 0,
                                                            LR_LOADFROMFILE | LR_DEFAULTSIZE));
        SetLastError(ERROR_SUCCESS);
        const BOOL added = data.hIcon && Shell_NotifyIconW(NIM_ADD, &data);
        const DWORD status = GetLastError();
        const BOOL removed = added && Shell_NotifyIconW(NIM_DELETE, &data);
        std::printf("Native tray %s size=%lu loaded=%d added=%d removed=%d status=%lu\n",
                    id == 1 ? "stock" : "NoTFS", data.cbSize, int(data.hIcon != nullptr),
                    int(added != 0), int(removed != 0), status);
        if (added && removed) ++passed;
        if (data.hIcon && !added && status == static_cast<DWORD>(E_FAIL)) ++unavailable;
        if (id == 2 && data.hIcon) DestroyIcon(data.hIcon);
    }
    if (unavailable == 2) {
        // Is this specific to the (window, ID) form of the call? Do not
        // classify the shell as unavailable if the SDK GUID variant works.
        data.hIcon = LoadIconW(nullptr, IDI_APPLICATION);
        data.uFlags |= NIF_GUID;
        data.guidItem = {0x78032618,0x354b,0x45b2,{0xa2,0xec,0x46,0x74,0x39,0x77,0x19,0x4a}};
        SetLastError(ERROR_SUCCESS);
        const BOOL added = Shell_NotifyIconW(NIM_ADD, &data);
        const DWORD status = GetLastError();
        const BOOL removed = added && Shell_NotifyIconW(NIM_DELETE, &data);
        std::printf("Native tray GUID added=%d removed=%d status=%lu\n",
                    int(added != 0), int(removed != 0), status);
        if (added || status != static_cast<DWORD>(E_FAIL)) unavailable = 0;
    }
    DestroyWindow(owner);
    // An unavailable shell must not mask a broken/missing NoTFS icon.
    return passed == 2 ? 0 : (unavailable == 2 ? 3 : 1);
}
