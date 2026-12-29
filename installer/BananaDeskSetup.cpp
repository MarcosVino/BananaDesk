// BananaDesk Official Custom Installer (BananaLab Design System — Zero Dependencies C++20/GDI+)
// Single-file ~2 MB setup: runs on any Windows 10/11 PC, installs to %LocalAppData%\BananaDesk (no UAC!),
// auto-installs .NET 9 Desktop Runtime if missing, creates shortcuts + Windows Uninstall entry + --uninstall support.
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <windowsx.h>
#include <dwmapi.h>
#include <gdiplus.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <mmdeviceapi.h>
#include <functiondiscoverykeys_devpkey.h>
#include <winhttp.h>
#include <tlhelp32.h>

#include <algorithm>
#include <atomic>
#include <filesystem>
#include <fstream>
#include <string>
#include <thread>
#include <vector>

namespace fs = std::filesystem;
using namespace Gdiplus;

static constexpr const wchar_t* kAppVersion = L"1.0.3";
static constexpr const wchar_t* kDotNet9Url =
    L"https://aka.ms/dotnet/9.0/windowsdesktop-runtime-win-x64.exe";
static constexpr const wchar_t* kVbCableUrl = L"https://vb-audio.com/Cable/";

enum ResId : int {
    IDR_PAYLOAD_EXE    = 101,
    IDR_PAYLOAD_ICO    = 102,
    IDR_PAYLOAD_AISRV  = 103,
    IDR_PAYLOAD_AIINST = 104
};

enum PageState { PAGE_WELCOME = 0, PAGE_INSTALLING = 1, PAGE_DONE = 2, PAGE_ERROR = 3 };

struct RectFBox {
    float x, y, w, h;
    bool Contains(float px, float py) const { return px >= x && px <= x + w && py >= y && py <= y + h; }
};

struct InstallerApp {
    HWND hwnd = nullptr;
    float dpiScale = 1.0f;
    PageState page = PAGE_WELCOME;

    bool hasDotNet9 = false;
    bool hasVbCable = false;
    std::wstring installDir;

    // User options
    bool optDesktopShortcut = true;
    bool optStartMenu = true;
    bool optRunAtStartup = false;
    bool optLaunchAfter = true;

    // Progress state
    std::atomic<int> progressPct{0};
    std::wstring statusText = L"Preparando instalação...";
    std::wstring errorText;
    CRITICAL_SECTION statusCs{};

    // Interactive hitboxes (in logical 620x490 coords)
    RectFBox rcChkDesktop{32, 260, 260, 26};
    RectFBox rcChkStartMenu{316, 260, 265, 26};
    RectFBox rcChkStartup{32, 294, 290, 26};
    RectFBox rcChkLaunch{316, 294, 265, 26};
    RectFBox rcPrimaryBtn{394, 422, 194, 42};
    RectFBox rcSecondaryBtn{216, 422, 166, 42};
    RectFBox rcVbBtn{32, 422, 232, 42};

    int hoveredId = 0; // 1=primary, 2=secondary, 3=vb
};

static InstallerApp g_app;

static void SetStatus(const std::wstring& txt, int pct = -1) {
    EnterCriticalSection(&g_app.statusCs);
    g_app.statusText = txt;
    LeaveCriticalSection(&g_app.statusCs);
    if (pct >= 0) g_app.progressPct.store(pct);
    if (g_app.hwnd) InvalidateRect(g_app.hwnd, nullptr, FALSE);
}

static std::wstring GetStatusCopy() {
    EnterCriticalSection(&g_app.statusCs);
    std::wstring s = g_app.statusText;
    LeaveCriticalSection(&g_app.statusCs);
    return s;
}

static std::wstring GetKnownFolder(REFKNOWNFOLDERID id) {
    PWSTR p = nullptr;
    std::wstring res;
    if (SUCCEEDED(SHGetKnownFolderPath(id, 0, nullptr, &p)) && p) {
        res = p;
        CoTaskMemFree(p);
    }
    return res;
}

static bool DetectDotNet9Desktop() {
    std::wstring base = L"C:\\Program Files\\dotnet\\shared\\Microsoft.WindowsDesktop.App";
    std::error_code ec;
    if (!fs::exists(base, ec)) return false;
    for (auto& entry : fs::directory_iterator(base, ec)) {
        if (!entry.is_directory(ec)) continue;
        std::wstring name = entry.path().filename().wstring();
        if (name.rfind(L"9.", 0) == 0) return true;
    }
    return false;
}

static bool DetectVbCable() {
    IMMDeviceEnumerator* enumerator = nullptr;
    if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL,
                                __uuidof(IMMDeviceEnumerator), (void**)&enumerator)) || !enumerator)
        return false;

    bool found = false;
    IMMDeviceCollection* col = nullptr;
    if (SUCCEEDED(enumerator->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, &col)) && col) {
        UINT count = 0;
        col->GetCount(&count);
        for (UINT i = 0; i < count && !found; ++i) {
            IMMDevice* dev = nullptr;
            if (SUCCEEDED(col->Item(i, &dev)) && dev) {
                IPropertyStore* store = nullptr;
                if (SUCCEEDED(dev->OpenPropertyStore(STGM_READ, &store)) && store) {
                    PROPVARIANT pv;
                    PropVariantInit(&pv);
                    if (SUCCEEDED(store->GetValue(PKEY_Device_FriendlyName, &pv)) && pv.vt == VT_LPWSTR && pv.pwszVal) {
                        std::wstring name(pv.pwszVal);
                        if (name.find(L"VB-Audio") != std::wstring::npos ||
                            name.find(L"CABLE Input") != std::wstring::npos) {
                            found = true;
                        }
                    }
                    PropVariantClear(&pv);
                    store->Release();
                }
                dev->Release();
            }
        }
        col->Release();
    }
    enumerator->Release();
    return found;
}

static void StopRunningProcess(const wchar_t* exeName) {
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return;
    PROCESSENTRY32W pe{sizeof(pe)};
    if (Process32FirstW(snap, &pe)) {
        do {
            if (_wcsicmp(pe.szExeFile, exeName) == 0) {
                HANDLE h = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, pe.th32ProcessID);
                if (h) {
                    TerminateProcess(h, 0);
                    WaitForSingleObject(h, 2000);
                    CloseHandle(h);
                }
            }
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);
}

static bool ExtractResourceToFile(int resId, const fs::path& dest) {
    HRSRC hRes = FindResourceW(nullptr, MAKEINTRESOURCEW(resId), RT_RCDATA);
    if (!hRes) return false;
    HGLOBAL hMem = LoadResource(nullptr, hRes);
    if (!hMem) return false;
    DWORD sz = SizeofResource(nullptr, hRes);
    const void* ptr = LockResource(hMem);
    if (!ptr || sz == 0) return false;

    std::error_code ec;
    fs::create_directories(dest.parent_path(), ec);
    std::ofstream out(dest, std::ios::binary | std::ios::trunc);
    if (!out) return false;
    out.write(static_cast<const char*>(ptr), static_cast<std::streamsize>(sz));
    return out.good();
}

static bool CreateShortcut(const fs::path& lnkPath, const fs::path& targetExe, const fs::path& iconPath, const wchar_t* desc) {
    IShellLinkW* psl = nullptr;
    if (FAILED(CoCreateInstance(CLSID_ShellLink, nullptr, CLSCTX_INPROC_SERVER, IID_IShellLinkW, (void**)&psl)))
        return false;
    psl->SetPath(targetExe.c_str());
    psl->SetWorkingDirectory(targetExe.parent_path().c_str());
    psl->SetDescription(desc);
    psl->SetIconLocation(iconPath.c_str(), 0);

    IPersistFile* ppf = nullptr;
    bool ok = false;
    if (SUCCEEDED(psl->QueryInterface(IID_IPersistFile, (void**)&ppf))) {
        std::error_code ec;
        fs::create_directories(lnkPath.parent_path(), ec);
        ok = SUCCEEDED(ppf->Save(lnkPath.c_str(), TRUE));
        ppf->Release();
    }
    psl->Release();
    return ok;
}

static bool DownloadFileWinHttp(const std::wstring& url, const fs::path& dest, int pctStart, int pctEnd) {
    URL_COMPONENTSW uc{sizeof(uc)};
    wchar_t hostBuf[256]{}, pathBuf[2048]{};
    uc.lpszHostName = hostBuf; uc.dwHostNameLength = 256;
    uc.lpszUrlPath = pathBuf;  uc.dwUrlPathLength = 2048;
    if (!WinHttpCrackUrl(url.c_str(), (DWORD)url.size(), 0, &uc)) return false;

    HINTERNET hSess = WinHttpOpen(L"BananaDesk-Setup/1.0", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                                  WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSess) return false;
    WinHttpSetTimeouts(hSess, 10000, 15000, 30000, 60000);
    HINTERNET hConn = WinHttpConnect(hSess, hostBuf, uc.nPort, 0);
    if (!hConn) { WinHttpCloseHandle(hSess); return false; }

    DWORD flags = (uc.nScheme == INTERNET_SCHEME_HTTPS) ? WINHTTP_FLAG_SECURE : 0;
    HINTERNET hReq = WinHttpOpenRequest(hConn, L"GET", pathBuf, nullptr, WINHTTP_NO_REFERER,
                                        WINHTTP_DEFAULT_ACCEPT_TYPES, flags);
    if (!hReq) { WinHttpCloseHandle(hConn); WinHttpCloseHandle(hSess); return false; }
    DWORD redir = WINHTTP_OPTION_REDIRECT_POLICY_ALWAYS;
    WinHttpSetOption(hReq, WINHTTP_OPTION_REDIRECT_POLICY, &redir, sizeof(redir));

    bool ok = false;
    if (WinHttpSendRequest(hReq, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
        WinHttpReceiveResponse(hReq, nullptr)) {
        DWORD status = 0, stSz = sizeof(status);
        WinHttpQueryHeaders(hReq, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                            WINHTTP_HEADER_NAME_BY_INDEX, &status, &stSz, WINHTTP_NO_HEADER_INDEX);
        DWORD totalBytes = 0, clSz = sizeof(totalBytes);
        WinHttpQueryHeaders(hReq, WINHTTP_QUERY_CONTENT_LENGTH | WINHTTP_QUERY_FLAG_NUMBER,
                            WINHTTP_HEADER_NAME_BY_INDEX, &totalBytes, &clSz, WINHTTP_NO_HEADER_INDEX);

        if (status == 200) {
            std::ofstream out(dest, std::ios::binary | std::ios::trunc);
            if (out) {
                char buf[32768];
                DWORD avail = 0, got = 0;
                uint64_t downloaded = 0;
                ok = true;
                while (WinHttpQueryDataAvailable(hReq, &avail) && avail > 0) {
                    DWORD toRead = std::min<DWORD>(avail, sizeof(buf));
                    if (!WinHttpReadData(hReq, buf, toRead, &got) || got == 0) { ok = false; break; }
                    out.write(buf, got);
                    downloaded += got;
                    if (totalBytes > 0) {
                        int pct = pctStart + (int)((pctEnd - pctStart) * std::min<double>(1.0, (double)downloaded / totalBytes));
                        g_app.progressPct.store(pct);
                        InvalidateRect(g_app.hwnd, nullptr, FALSE);
                    }
                }
            }
        }
    }
    WinHttpCloseHandle(hReq);
    WinHttpCloseHandle(hConn);
    WinHttpCloseHandle(hSess);
    return ok;
}

static void RegisterWindowsUninstall(const fs::path& dir, const fs::path& icoPath, const fs::path& uninstExe) {
    HKEY hKey = nullptr;
    const wchar_t* subKey = L"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\BananaDesk";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, subKey, 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) != ERROR_SUCCESS)
        return;

    auto setStr = [&](const wchar_t* name, const std::wstring& val) {
        RegSetValueExW(hKey, name, 0, REG_SZ, (const BYTE*)val.c_str(), (DWORD)((val.size() + 1) * sizeof(wchar_t)));
    };
    DWORD noModify = 1, estSizeKb = 2400;
    setStr(L"DisplayName", L"BananaDesk (BananaLab)");
    setStr(L"DisplayVersion", kAppVersion);
    setStr(L"Publisher", L"BananaLab");
    setStr(L"InstallLocation", dir.wstring());
    setStr(L"DisplayIcon", icoPath.wstring());
    setStr(L"UninstallString", L"\"" + uninstExe.wstring() + L"\" --uninstall");
    setStr(L"URLInfoAbout", L"https://github.com/MarcosVino/BananaDesk");
    RegSetValueExW(hKey, L"NoModify", 0, REG_DWORD, (const BYTE*)&noModify, sizeof(noModify));
    RegSetValueExW(hKey, L"NoRepair", 0, REG_DWORD, (const BYTE*)&noModify, sizeof(noModify));
    RegSetValueExW(hKey, L"EstimatedSize", 0, REG_DWORD, (const BYTE*)&estSizeKb, sizeof(estSizeKb));
    RegCloseKey(hKey);
}

static void SetStartupRegistry(bool enable, const fs::path& exePath) {
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run", 0, KEY_WRITE, &hKey) != ERROR_SUCCESS)
        return;
    if (enable) {
        std::wstring cmd = L"\"" + exePath.wstring() + L"\" --tray";
        RegSetValueExW(hKey, L"BananaDesk", 0, REG_SZ, (const BYTE*)cmd.c_str(), (DWORD)((cmd.size() + 1) * sizeof(wchar_t)));
    } else {
        RegDeleteValueW(hKey, L"BananaDesk");
    }
    RegCloseKey(hKey);
}

static void RunInstallThread() {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    fs::path dir(g_app.installDir);
    fs::path exePath = dir / L"BananaDesk.exe";
    fs::path icoPath = dir / L"app.ico";
    fs::path aiSrvPath = dir / L"ai-worker" / L"voxdeck_ai_server.py";
    fs::path aiInstPath = dir / L"install-ai-module.ps1";
    fs::path uninstExe = dir / L"Uninstall.exe";

    try {
        SetStatus(L"Verificando processos ativos...", 8);
        StopRunningProcess(L"BananaDesk.exe");
        StopRunningProcess(L"VoxDeck.exe");
        Sleep(250);

        if (!g_app.hasDotNet9) {
            SetStatus(L"Baixando Microsoft .NET 9 Desktop Runtime (oficial)...", 15);
            wchar_t tmpDir[MAX_PATH]{};
            GetTempPathW(MAX_PATH, tmpDir);
            fs::path rtExe = fs::path(tmpDir) / L"bananadesk_dotnet9_desktop.exe";
            if (!DownloadFileWinHttp(kDotNet9Url, rtExe, 15, 52)) {
                throw std::runtime_error("Falha ao baixar o Microsoft .NET 9 Desktop Runtime. Verifique sua internet.");
            }
            SetStatus(L"Instalando .NET 9 Desktop Runtime (aguarde)...", 56);
            SHELLEXECUTEINFOW sei{sizeof(sei)};
            sei.fMask = SEE_MASK_NOCLOSEPROCESS;
            sei.lpVerb = L"open";
            sei.lpFile = rtExe.c_str();
            sei.lpParameters = L"/install /quiet /norestart";
            sei.nShow = SW_HIDE;
            if (!ShellExecuteExW(&sei) || !sei.hProcess)
                throw std::runtime_error("Não foi possível executar o instalador do .NET 9 Runtime.");
            WaitForSingleObject(sei.hProcess, 180000);
            CloseHandle(sei.hProcess);
            std::error_code ec;
            fs::remove(rtExe, ec);
            g_app.hasDotNet9 = DetectDotNet9Desktop();
        }

        SetStatus(L"Instalando BananaDesk em " + dir.wstring() + L"...", 66);
        std::error_code ec;
        fs::create_directories(dir, ec);
        if (!ExtractResourceToFile(IDR_PAYLOAD_EXE, exePath))
            throw std::runtime_error("Não foi possível extrair BananaDesk.exe (feche o app se estiver aberto).");
        ExtractResourceToFile(IDR_PAYLOAD_ICO, icoPath);
        ExtractResourceToFile(IDR_PAYLOAD_AISRV, aiSrvPath);
        ExtractResourceToFile(IDR_PAYLOAD_AIINST, aiInstPath);

        // Copy self as Uninstall.exe so Windows Add/Remove Programs can uninstall cleanly
        wchar_t selfPath[MAX_PATH * 2]{};
        GetModuleFileNameW(nullptr, selfPath, MAX_PATH * 2);
        if (_wcsicmp(selfPath, uninstExe.c_str()) != 0)
            CopyFileW(selfPath, uninstExe.c_str(), FALSE);

        SetStatus(L"Criando atalhos e registrando no Windows...", 84);
        if (g_app.optDesktopShortcut) {
            fs::path desk = GetKnownFolder(FOLDERID_Desktop);
            if (!desk.empty())
                CreateShortcut(desk / L"BananaDesk.lnk", exePath, icoPath, L"BananaDesk — Modulador de Voz & Soundboard (BananaLab)");
        }
        if (g_app.optStartMenu) {
            fs::path progs = GetKnownFolder(FOLDERID_Programs);
            if (!progs.empty())
                CreateShortcut(progs / L"BananaLab" / L"BananaDesk.lnk", exePath, icoPath, L"BananaDesk — Modulador de Voz & Soundboard (BananaLab)");
        }
        SetStartupRegistry(g_app.optRunAtStartup, exePath);
        RegisterWindowsUninstall(dir, icoPath, uninstExe);

        SetStatus(L"BananaDesk instalado com sucesso!", 100);
        g_app.page = PAGE_DONE;
    } catch (const std::exception& ex) {
        int n = MultiByteToWideChar(CP_UTF8, 0, ex.what(), -1, nullptr, 0);
        std::wstring w(n > 0 ? n - 1 : 0, L'\0');
        MultiByteToWideChar(CP_UTF8, 0, ex.what(), -1, w.data(), n);
        g_app.errorText = w;
        g_app.page = PAGE_ERROR;
    }

    CoUninitialize();
    InvalidateRect(g_app.hwnd, nullptr, FALSE);
}

static int RunUninstallFlow() {
    int ans = MessageBoxW(
        nullptr,
        L"Deseja desinstalar o BananaDesk do seu computador?\n\n"
        L"Seus sons do Soundboard e vozes clonadas em %AppData%\\BananaDesk serão preservados.",
        L"Desinstalar BananaDesk — BananaLab",
        MB_YESNO | MB_ICONQUESTION);
    if (ans != IDYES) return 0;

    StopRunningProcess(L"BananaDesk.exe");
    Sleep(300);

    std::error_code ec;
    fs::path desk = GetKnownFolder(FOLDERID_Desktop);
    if (!desk.empty()) fs::remove(desk / L"BananaDesk.lnk", ec);
    fs::path progs = GetKnownFolder(FOLDERID_Programs);
    if (!progs.empty()) fs::remove(progs / L"BananaLab" / L"BananaDesk.lnk", ec);

    SetStartupRegistry(false, L"");
    RegDeleteTreeW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\BananaDesk");

    fs::path dir = fs::path(GetKnownFolder(FOLDERID_LocalAppData)) / L"BananaDesk";
    // Schedule directory cleanup via cmd after Uninstall.exe exits
    std::wstring cmd = L"/c ping 127.0.0.1 -n 2 >nul & rmdir /s /q \"" + dir.wstring() + L"\"";
    ShellExecuteW(nullptr, L"open", L"cmd.exe", cmd.c_str(), nullptr, SW_HIDE);

    MessageBoxW(nullptr, L"BananaDesk foi removido com sucesso!", L"BananaDesk — Desinstalado", MB_OK | MB_ICONINFORMATION);
    return 0;
}

// --- Custom BananaLab GDI+ Rendering ---

static void AddRoundedRect(GraphicsPath& p, float x, float y, float w, float h, float r) {
    float d = r * 2.0f;
    p.AddArc(x, y, d, d, 180, 90);
    p.AddArc(x + w - d, y, d, d, 270, 90);
    p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
    p.AddArc(x, y + h - d, d, d, 90, 90);
    p.CloseFigure();
}

static void FillRoundRect(Graphics& g, float x, float y, float w, float h, float r, Color fill, Color border, float bw = 1.0f) {
    GraphicsPath p;
    AddRoundedRect(p, x, y, w, h, r);
    SolidBrush b(fill);
    g.FillPath(&b, &p);
    if (bw > 0.0f && border.GetAlpha() > 0) {
        Pen pen(border, bw);
        g.DrawPath(&pen, &p);
    }
}

static void DrawBananaLogo(Graphics& g, float x, float y, float size) {
    float k = size / 64.0f;
    FillRoundRect(g, x, y, size, size, 12.0f * k, Color(255, 36, 31, 24), Color(255, 245, 200, 66), 2.0f * k);

    GraphicsPath bp;
    auto pt = [&](float px, float py) { return PointF(x + px * k, y + py * k); };
    bp.AddBezier(pt(15.0f, 43.5f), pt(24.0f, 53.5f), pt(43.5f, 51.0f), pt(50.5f, 36.5f));
    bp.AddBezier(pt(50.5f, 36.5f), pt(54.5f, 27.5f), pt(53.0f, 18.5f), pt(46.5f, 13.5f));
    bp.AddBezier(pt(46.5f, 13.5f), pt(44.5f, 12.5f), pt(43.5f, 14.5f), pt(44.0f, 17.0f));
    bp.AddBezier(pt(44.0f, 17.0f), pt(45.0f, 25.5f), pt(40.5f, 33.5f), pt(33.5f, 38.5f));
    bp.AddBezier(pt(33.5f, 38.5f), pt(26.5f, 43.2f), pt(19.5f, 42.5f), pt(15.8f, 40.5f));
    bp.AddBezier(pt(15.8f, 40.5f), pt(13.8f, 39.8f), pt(13.4f, 42.0f), pt(15.0f, 43.5f));
    bp.CloseFigure();

    SolidBrush bananaBr(Color(255, 245, 200, 66));
    g.FillPath(&bananaBr, &bp);
    Pen outlinePen(Color(255, 79, 54, 12), 2.0f * k);
    outlinePen.SetLineJoin(LineJoinRound);
    g.DrawPath(&outlinePen, &bp);

    Pen hiPen(Color(255, 255, 243, 184), 2.2f * k);
    hiPen.SetStartCap(LineCapRound); hiPen.SetEndCap(LineCapRound);
    g.DrawBezier(&hiPen, pt(22.5f, 44.8f), pt(32.5f, 46.5f), pt(42.5f, 41.5f), pt(47.0f, 31.5f));

    Pen stemPen(Color(255, 133, 90, 20), 3.0f * k);
    stemPen.SetStartCap(LineCapRound); stemPen.SetEndCap(LineCapRound);
    g.DrawLine(&stemPen, pt(46.2f, 13.5f), pt(50.5f, 9.8f));

    Pen wavePen(Color(255, 141, 191, 106), 2.2f * k);
    wavePen.SetStartCap(LineCapRound); wavePen.SetEndCap(LineCapRound);
    g.DrawArc(&wavePen, x + 12 * k, y + 13 * k, 14 * k, 14 * k, 210, 75);
    g.DrawArc(&wavePen, x + 17 * k, y + 18 * k, 10 * k, 10 * k, 210, 75);
}

static void DrawCheckbox(Graphics& g, const RectFBox& rc, bool checked, const wchar_t* label, Font& font) {
    float bx = rc.x, by = rc.y + 4;
    FillRoundRect(g, bx, by, 18, 18, 5,
                  checked ? Color(255, 245, 200, 66) : Color(255, 36, 31, 24),
                  checked ? Color(255, 245, 200, 66) : Color(255, 74, 64, 51), 1.3f);
    if (checked) {
        Pen ck(Color(255, 31, 22, 8), 2.3f);
        ck.SetStartCap(LineCapRound); ck.SetEndCap(LineCapRound);
        g.DrawLine(&ck, bx + 4.0f, by + 9.0f, bx + 7.5f, by + 12.8f);
        g.DrawLine(&ck, bx + 7.5f, by + 12.8f, bx + 14.0f, by + 5.2f);
    }
    SolidBrush txt(checked ? Color(255, 244, 237, 225) : Color(255, 181, 168, 147));
    g.DrawString(label, -1, &font, PointF(bx + 26, by - 1), &txt);
}

static void DrawButton(Graphics& g, const RectFBox& rc, const wchar_t* text, bool primary, bool hovered, Font& font) {
    Color bg = primary
        ? (hovered ? Color(255, 255, 212, 94) : Color(255, 245, 200, 66))
        : (hovered ? Color(255, 44, 38, 30) : Color(255, 36, 31, 24));
    Color bd = primary ? bg : (hovered ? Color(255, 74, 64, 51) : Color(255, 51, 44, 35));
    Color fg = primary ? Color(255, 31, 22, 8) : Color(255, 244, 237, 225);

    FillRoundRect(g, rc.x, rc.y, rc.w, rc.h, 8.0f, bg, bd, 1.0f);
    StringFormat sf;
    sf.SetAlignment(StringAlignmentCenter);
    sf.SetLineAlignment(StringAlignmentCenter);
    SolidBrush br(fg);
    RectF r(rc.x, rc.y, rc.w, rc.h);
    g.DrawString(text, -1, &font, r, &sf, &br);
}

static void PaintWindow(HWND hwnd) {
    PAINTSTRUCT ps;
    HDC hdc = BeginPaint(hwnd, &ps);
    RECT cr;
    GetClientRect(hwnd, &cr);
    int W = cr.right - cr.left, H = cr.bottom - cr.top;

    // Double buffer for zero flicker
    HDC memDC = CreateCompatibleDC(hdc);
    HBITMAP memBmp = CreateCompatibleBitmap(hdc, W, H);
    HGDIOBJ oldBmp = SelectObject(memDC, memBmp);

    Graphics g(memDC);
    g.SetSmoothingMode(SmoothingModeAntiAlias);
    g.SetTextRenderingHint(TextRenderingHintClearTypeGridFit);
    g.ScaleTransform(g_app.dpiScale, g_app.dpiScale);

    // Background (#14110D)
    g.Clear(Color(255, 20, 17, 13));

    FontFamily ff(L"Segoe UI");
    Font fTitle(&ff, 21, FontStyleBold, UnitPixel);
    Font fSub(&ff, 12.5f, FontStyleRegular, UnitPixel);
    Font fBadge(&ff, 10.5f, FontStyleBold, UnitPixel);
    Font fCardTitle(&ff, 13.5f, FontStyleBold, UnitPixel);
    Font fBody(&ff, 12.5f, FontStyleRegular, UnitPixel);
    Font fSmall(&ff, 11.5f, FontStyleRegular, UnitPixel);
    Font fBtn(&ff, 13.5f, FontStyleBold, UnitPixel);

    SolidBrush cText(Color(255, 244, 237, 225));
    SolidBrush cText2(Color(255, 181, 168, 147));
    SolidBrush cMuted(Color(255, 168, 156, 139));
    SolidBrush cBanana(Color(255, 245, 200, 66));
    SolidBrush cLeaf(Color(255, 141, 191, 106));
    SolidBrush cDanger(Color(255, 243, 163, 149));

    // Top Hero Header Surface (#1B1712)
    SolidBrush surfBr(Color(255, 27, 23, 18));
    g.FillRectangle(&surfBr, 0.0f, 0.0f, 620.0f, 102.0f);
    Pen linePen(Color(255, 51, 44, 35), 1.0f);
    g.DrawLine(&linePen, 0.0f, 102.0f, 620.0f, 102.0f);

    DrawBananaLogo(g, 28, 22, 56);
    g.DrawString(L"BananaDesk", -1, &fTitle, PointF(98, 22), &cText);

    // BananaLab family pill
    FillRoundRect(g, 238, 28, 146, 20, 6, Color(38, 245, 200, 66), Color(90, 245, 200, 66), 1.0f);
    std::wstring badgeTxt = std::wstring(L"BANANALAB • v") + kAppVersion;
    g.DrawString(badgeTxt.c_str(), -1, &fBadge, PointF(248, 31), &cBanana);

    g.DrawString(L"Modulador de Voz, Soundboard & Clonagem IA — Ultra Leve", -1, &fSub, PointF(98, 54), &cText2);

    if (g_app.page == PAGE_WELCOME) {
        // System Readiness Card
        FillRoundRect(g, 28, 120, 564, 122, 12, Color(255, 27, 23, 18), Color(255, 51, 44, 35), 1.0f);
        g.DrawString(L"Verificação rápida do sistema", -1, &fCardTitle, PointF(44, 132), &cText);

        // Dot 1: App footprint
        SolidBrush bLeaf(Color(255, 141, 191, 106));
        g.FillEllipse(&bLeaf, 46.0f, 163.0f, 8.0f, 8.0f);
        g.DrawString(L"Instalação base ultra leve (~2 MB) • Módulo IA opcional sob demanda", -1, &fBody, PointF(62, 158), &cText2);

        // Dot 2: .NET 9 Runtime
        SolidBrush bDotNet(g_app.hasDotNet9 ? Color(255, 141, 191, 106) : Color(255, 245, 200, 66));
        g.FillEllipse(&bDotNet, 46.0f, 188.0f, 8.0f, 8.0f);
        g.DrawString(g_app.hasDotNet9
            ? L"Microsoft .NET 9 Desktop Runtime detectado (pronto!)"
            : L"Microsoft .NET 9 Runtime será baixado automaticamente (~55 MB)",
            -1, &fBody, PointF(62, 183), g_app.hasDotNet9 ? &cLeaf : &cBanana);

        // Dot 3: VB-Cable
        SolidBrush bVb(g_app.hasVbCable ? Color(255, 141, 191, 106) : Color(255, 245, 200, 66));
        g.FillEllipse(&bVb, 46.0f, 213.0f, 8.0f, 8.0f);
        g.DrawString(g_app.hasVbCable
            ? L"VB-Audio Virtual Cable detectado (pronto para o Discord!)"
            : L"VB-Cable não encontrado — link oficial gratuito exibido ao finalizar",
            -1, &fBody, PointF(62, 208), g_app.hasVbCable ? &cLeaf : &cBanana);

        // Options
        DrawCheckbox(g, g_app.rcChkDesktop, g_app.optDesktopShortcut, L"Criar atalho na Área de Trabalho", fBody);
        DrawCheckbox(g, g_app.rcChkStartMenu, g_app.optStartMenu, L"Criar atalho no Menu Iniciar", fBody);
        DrawCheckbox(g, g_app.rcChkStartup, g_app.optRunAtStartup, L"Iniciar na bandeja com o Windows", fBody);
        DrawCheckbox(g, g_app.rcChkLaunch, g_app.optLaunchAfter, L"Abrir BananaDesk ao concluir", fBody);

        // Destination Info Strip
        FillRoundRect(g, 28, 338, 564, 54, 10, Color(255, 27, 23, 18), Color(255, 51, 44, 35), 1.0f);
        g.DrawString(L"Pasta de instalação (sem exigir permissão de administrador):", -1, &fSmall, PointF(44, 346), &cMuted);
        g.DrawString(g_app.installDir.c_str(), -1, &fBody, PointF(44, 365), &cText);

        DrawButton(g, g_app.rcSecondaryBtn, L"Cancelar", false, g_app.hoveredId == 2, fBtn);
        DrawButton(g, g_app.rcPrimaryBtn, L"Instalar Agora", true, g_app.hoveredId == 1, fBtn);
    }
    else if (g_app.page == PAGE_INSTALLING) {
        FillRoundRect(g, 28, 150, 564, 180, 12, Color(255, 27, 23, 18), Color(255, 51, 44, 35), 1.0f);
        g.DrawString(L"Instalando BananaDesk...", -1, &fTitle, PointF(48, 174), &cBanana);

        std::wstring st = GetStatusCopy();
        g.DrawString(st.c_str(), -1, &fBody, PointF(48, 214), &cText);

        int pct = std::clamp(g_app.progressPct.load(), 0, 100);
        FillRoundRect(g, 48, 250, 524, 14, 7, Color(255, 20, 17, 13), Color(255, 51, 44, 35), 1.0f);
        if (pct > 0) {
            float fillW = std::max(14.0f, 524.0f * pct / 100.0f);
            FillRoundRect(g, 48, 250, fillW, 14, 7, Color(255, 245, 200, 66), Color(0, 0, 0, 0), 0.0f);
        }
        std::wstring pctTxt = std::to_wstring(pct) + L"%";
        g.DrawString(pctTxt.c_str(), -1, &fCardTitle, PointF(48, 276), &cBanana);
        g.DrawString(L"Atualizações futuras chegam automaticamente dentro do app!", -1, &fSmall, PointF(110, 278), &cMuted);
    }
    else if (g_app.page == PAGE_DONE) {
        FillRoundRect(g, 28, 132, 564, 240, 12, Color(255, 27, 23, 18), Color(100, 141, 191, 106), 1.2f);
        g.DrawString(L"Instalação concluída!", -1, &fTitle, PointF(48, 156), &cLeaf);
        g.DrawString(L"O BananaDesk está pronto para usar no seu PC com atualizações automáticas.", -1, &fBody, PointF(48, 192), &cText);

        g.DrawString(L"Próximo passo no Discord:", -1, &fCardTitle, PointF(48, 228), &cBanana);
        g.DrawString(L"1. Em Voz e Vídeo → Dispositivo de Entrada, escolha CABLE Output (VB-Audio).\n"
                     L"2. Desative Supressão de Ruído (Krisp) e Cancelamento de Eco no Discord.\n"
                     L"3. O Módulo IA (clonagem de voz) fica na aba Vozes IA — só pesa se você ligar!",
                     -1, &fBody, PointF(48, 252), &cText2);

        if (!g_app.hasVbCable) {
            DrawButton(g, g_app.rcVbBtn, L"Baixar VB-Cable (Oficial)", false, g_app.hoveredId == 3, fBtn);
        }
        DrawButton(g, g_app.rcPrimaryBtn, g_app.optLaunchAfter ? L"Abrir BananaDesk" : L"Concluir", true, g_app.hoveredId == 1, fBtn);
    }
    else if (g_app.page == PAGE_ERROR) {
        FillRoundRect(g, 28, 140, 564, 210, 12, Color(255, 36, 22, 20), Color(140, 231, 101, 79), 1.2f);
        g.DrawString(L"Ops! Erro na instalação", -1, &fTitle, PointF(48, 162), &cDanger);
        RectF errRc(48, 202, 524, 130);
        g.DrawString(g_app.errorText.c_str(), -1, &fBody, errRc, nullptr, &cText);
        DrawButton(g, g_app.rcPrimaryBtn, L"Fechar", false, g_app.hoveredId == 1, fBtn);
    }

    // Bottom footer border
    g.DrawLine(&linePen, 0.0f, 404.0f, 620.0f, 404.0f);

    BitBlt(hdc, 0, 0, W, H, memDC, 0, 0, SRCCOPY);
    SelectObject(memDC, oldBmp);
    DeleteObject(memBmp);
    DeleteDC(memDC);
    EndPaint(hwnd, &ps);
}

static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
    switch (msg) {
        case WM_PAINT:
            PaintWindow(hwnd);
            return 0;
        case WM_ERASEBKGND:
            return 1;
        case WM_MOUSEMOVE: {
            float x = GET_X_LPARAM(lParam) / g_app.dpiScale;
            float y = GET_Y_LPARAM(lParam) / g_app.dpiScale;
            int hov = 0;
            if (g_app.page == PAGE_WELCOME) {
                if (g_app.rcPrimaryBtn.Contains(x, y)) hov = 1;
                else if (g_app.rcSecondaryBtn.Contains(x, y)) hov = 2;
            } else if (g_app.page == PAGE_DONE) {
                if (g_app.rcPrimaryBtn.Contains(x, y)) hov = 1;
                else if (!g_app.hasVbCable && g_app.rcVbBtn.Contains(x, y)) hov = 3;
            } else if (g_app.page == PAGE_ERROR) {
                if (g_app.rcPrimaryBtn.Contains(x, y)) hov = 1;
            }
            if (hov != g_app.hoveredId) {
                g_app.hoveredId = hov;
                InvalidateRect(hwnd, nullptr, FALSE);
            }
            bool clickable = hov != 0 || (g_app.page == PAGE_WELCOME &&
                (g_app.rcChkDesktop.Contains(x, y) || g_app.rcChkStartMenu.Contains(x, y) ||
                 g_app.rcChkStartup.Contains(x, y) || g_app.rcChkLaunch.Contains(x, y)));
            SetCursor(LoadCursorW(nullptr, clickable ? IDC_HAND : IDC_ARROW));
            return 0;
        }
        case WM_LBUTTONUP: {
            float x = GET_X_LPARAM(lParam) / g_app.dpiScale;
            float y = GET_Y_LPARAM(lParam) / g_app.dpiScale;
            if (g_app.page == PAGE_WELCOME) {
                if (g_app.rcChkDesktop.Contains(x, y)) { g_app.optDesktopShortcut = !g_app.optDesktopShortcut; InvalidateRect(hwnd, nullptr, FALSE); }
                else if (g_app.rcChkStartMenu.Contains(x, y)) { g_app.optStartMenu = !g_app.optStartMenu; InvalidateRect(hwnd, nullptr, FALSE); }
                else if (g_app.rcChkStartup.Contains(x, y)) { g_app.optRunAtStartup = !g_app.optRunAtStartup; InvalidateRect(hwnd, nullptr, FALSE); }
                else if (g_app.rcChkLaunch.Contains(x, y)) { g_app.optLaunchAfter = !g_app.optLaunchAfter; InvalidateRect(hwnd, nullptr, FALSE); }
                else if (g_app.rcSecondaryBtn.Contains(x, y)) { PostQuitMessage(0); }
                else if (g_app.rcPrimaryBtn.Contains(x, y)) {
                    g_app.page = PAGE_INSTALLING;
                    g_app.hoveredId = 0;
                    InvalidateRect(hwnd, nullptr, FALSE);
                    std::thread(RunInstallThread).detach();
                }
            } else if (g_app.page == PAGE_DONE) {
                if (!g_app.hasVbCable && g_app.rcVbBtn.Contains(x, y)) {
                    ShellExecuteW(nullptr, L"open", kVbCableUrl, nullptr, nullptr, SW_SHOWNORMAL);
                } else if (g_app.rcPrimaryBtn.Contains(x, y)) {
                    if (g_app.optLaunchAfter) {
                        fs::path exe = fs::path(g_app.installDir) / L"BananaDesk.exe";
                        ShellExecuteW(nullptr, L"open", exe.c_str(), nullptr, g_app.installDir.c_str(), SW_SHOWNORMAL);
                    }
                    PostQuitMessage(0);
                }
            } else if (g_app.page == PAGE_ERROR) {
                if (g_app.rcPrimaryBtn.Contains(x, y)) PostQuitMessage(1);
            }
            return 0;
        }
        case WM_CLOSE:
            if (g_app.page == PAGE_INSTALLING) return 0; // avoid half-install on accidental close
            DestroyWindow(hwnd);
            return 0;
        case WM_DESTROY:
            PostQuitMessage(0);
            return 0;
    }
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, PWSTR lpCmdLine, int) {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    InitializeCriticalSection(&g_app.statusCs);

    if (lpCmdLine && wcsstr(lpCmdLine, L"--uninstall") != nullptr) {
        int r = RunUninstallFlow();
        CoUninitialize();
        return r;
    }

    g_app.hasDotNet9 = DetectDotNet9Desktop();
    g_app.hasVbCable = DetectVbCable();
    g_app.installDir = (fs::path(GetKnownFolder(FOLDERID_LocalAppData)) / L"BananaDesk").wstring();

    GdiplusStartupInput gdiIn;
    ULONG_PTR gdiToken = 0;
    GdiplusStartup(&gdiToken, &gdiIn, nullptr);

    WNDCLASSEXW wc{sizeof(wc)};
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.hIcon = LoadIconW(hInst, MAKEINTRESOURCEW(1));
    wc.hIconSm = wc.hIcon;
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.lpszClassName = L"BananaDeskSetupWindow";
    RegisterClassExW(&wc);

    HDC scr = GetDC(nullptr);
    g_app.dpiScale = GetDeviceCaps(scr, LOGPIXELSX) / 96.0f;
    ReleaseDC(nullptr, scr);

    int cw = (int)(620 * g_app.dpiScale);
    int ch = (int)(482 * g_app.dpiScale);
    DWORD style = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX;
    RECT wr{0, 0, cw, ch};
    AdjustWindowRectEx(&wr, style, FALSE, 0);
    int ww = wr.right - wr.left, wh = wr.bottom - wr.top;
    int sx = (GetSystemMetrics(SM_CXSCREEN) - ww) / 2;
    int sy = (GetSystemMetrics(SM_CYSCREEN) - wh) / 2;

    g_app.hwnd = CreateWindowExW(0, wc.lpszClassName, L"Instalador BananaDesk — BananaLab",
                                 style, sx, sy, ww, wh, nullptr, nullptr, hInst, nullptr);

    // Apply BananaLab Dark Titlebar (Windows 11 / 10 2004+)
    BOOL dark = TRUE;
    DwmSetWindowAttribute(g_app.hwnd, 20, &dark, sizeof(dark));
    COLORREF capColor = RGB(27, 23, 18);   // #1B1712
    COLORREF txtColor = RGB(244, 237, 225); // #F4EDE1
    COLORREF bdrColor = RGB(51, 44, 35);    // #332C23
    DwmSetWindowAttribute(g_app.hwnd, 35, &capColor, sizeof(capColor));
    DwmSetWindowAttribute(g_app.hwnd, 36, &txtColor, sizeof(txtColor));
    DwmSetWindowAttribute(g_app.hwnd, 34, &bdrColor, sizeof(bdrColor));

    ShowWindow(g_app.hwnd, SW_SHOW);
    UpdateWindow(g_app.hwnd);

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0)) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    GdiplusShutdown(gdiToken);
    DeleteCriticalSection(&g_app.statusCs);
    CoUninitialize();
    return 0;
}
