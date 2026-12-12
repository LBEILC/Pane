#define NOMINMAX
#include <windows.h>
#include <shlobj.h>
#include <vector>
#include <string>

namespace {
constexpr ULONG_PTR signature = 0x454B5241;
struct Reply {
    DWORD pid;
    std::vector<BYTE> bytes;
};

// 每次请求独占一个 HWND，销毁后迟到的应答不会混入下一次查询。
LRESULT CALLBACK Receive(HWND hwnd, UINT msg, WPARAM sender, LPARAM data) {
    if (msg != WM_COPYDATA) return DefWindowProcW(hwnd, msg, sender, data);
    auto reply = reinterpret_cast<Reply*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    auto cds = reinterpret_cast<const COPYDATASTRUCT*>(data);
    DWORD pid = 0;
    if (!reply || !reply->bytes.empty() || !cds || cds->dwData != signature ||
        !cds->lpData || !cds->cbData || cds->cbData > 1024 * 1024 ||
        !GetWindowThreadProcessId(reinterpret_cast<HWND>(sender), &pid) || pid != reply->pid) return FALSE;
    try {
        auto first = static_cast<const BYTE*>(cds->lpData);
        reply->bytes.assign(first, first + cds->cbData);
        return TRUE;
    } catch (...) { return FALSE; }
}

bool Matches(HWND hwnd, const wchar_t* name) {
    wchar_t actual[256]{};
    return GetClassNameW(hwnd, actual, 256) && wcscmp(actual, name) == 0;
}
}

extern "C" __declspec(dllexport) HWND PaneArkeFind(const wchar_t* name) {
    // 按类筛选的顶层 Z 序查找，没装 Arke 时只查一次，不逐一跨边界读取窗口类。
    HWND hwnd = nullptr;
    while ((hwnd = FindWindowExW(GetDesktopWindow(), hwnd, name, nullptr)))
        if (Matches(hwnd, name)) return hwnd;
    return nullptr;
}

using Consume = void(__stdcall*)(const BYTE*, int);
extern "C" __declspec(dllexport) bool PaneArkeQuery(HWND target, const wchar_t* name, Consume consume) {
    DWORD pid = 0;
    if (!Matches(target, name) || !GetWindowThreadProcessId(target, &pid)) return false;
    HWND hwnd = CreateWindowExW(0, L"STATIC", nullptr, 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, nullptr, nullptr);
    if (!hwnd) return false;
    Reply reply{pid, {}};
    auto original = SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(Receive));
    ChangeWindowMessageFilterEx(hwnd, WM_COPYDATA, MSGFLT_ALLOW, nullptr);
    SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(&reply));
    char request[] = R"({"v":1,"cmd":"state","selection":false})";
    COPYDATASTRUCT cds{signature, sizeof(request) - 1, request};
    DWORD_PTR accepted = 0;
    SetLastError(ERROR_SUCCESS);
    // 等待期间要派发 Arke 同步回发的 WM_COPYDATA，不能用 SMTO_BLOCK。
    auto sent = SendMessageTimeoutW(target, WM_COPYDATA, reinterpret_cast<WPARAM>(hwnd),
        reinterpret_cast<LPARAM>(&cds), SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, 100, &accepted);
    auto error = GetLastError();
    SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
    if (original) SetWindowLongPtrW(hwnd, GWLP_WNDPROC, original);
    DestroyWindow(hwnd);
    if (sent && accepted && !reply.bytes.empty()) consume(reply.bytes.data(), static_cast<int>(reply.bytes.size()));
    // 部分系统超时返回 0 且不设置 last-error。
    return !sent && (error == ERROR_TIMEOUT || error == ERROR_SUCCESS);
}

extern "C" __declspec(dllexport) int PaneArkeDriveName(const wchar_t* root, wchar_t* name, int size) {
    auto type = GetDriveTypeW(root);
    if (type != DRIVE_FIXED && type != DRIVE_REMOVABLE && type != DRIVE_CDROM && type != DRIVE_RAMDISK) return 0;
    SHFILEINFOW info{};
    if (!SHGetFileInfoW(root, 0, &info, sizeof(info), SHGFI_DISPLAYNAME)) return 0;
    return wcscpy_s(name, size, info.szDisplayName) == 0;
}
