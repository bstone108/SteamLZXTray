/* Steam LZX Tray native installer / bootstrapper.
 *
 * No .NET dependency. A small status window shows each step; no menu and no
 * choices. On success the window closes itself. Errors are shown in the window
 * and a message box. Logs append to the app's usual log file.
 *
 * This exe is never the installed app. It keeps the installed copy's flavor
 * (or, for a fresh install, detects the .NET 8 Desktop Runtime x64) and
 * downloads SteamLZXTray-noframework.exe (lite) or
 * SteamLZXTray-withframework.exe (full) from the same GitHub release. A missing
 * or broken file falls through to the next candidate (other still-newer
 * releases, then a newer installer; see release_logic.c). It verifies SHA256SUMS
 * and either offers the real exe to a running copy through the existing
 * handoff (STAGED) or, when launched with --update / with nothing to hand off
 * to, stops the running install, copies the real exe into place, and starts it.
 * It never copies itself to the install path and never downgrades.
 */
#define WIN32_LEAN_AND_MEAN
#define _CRT_SECURE_NO_WARNINGS
#include <windows.h>
#include <winhttp.h>
#include <bcrypt.h>
#include <tlhelp32.h>
#include "release_logic.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>
#include <ctype.h>

#ifdef _MSC_VER
#pragma comment(lib, "winhttp.lib")
#pragma comment(lib, "bcrypt.lib")
#pragma comment(lib, "version.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "user32.lib")
#endif

#define EXIT_EVENT   L"Local\\SteamLZXTray.Exit.v1"
#define SHOW_EVENT   L"Local\\SteamLZXTray.ShowWindow.v1"
#define API_URL      L"https://api.github.com/repos/bstone108/SteamLZXTray/releases?per_page=100"
#define WM_APP_STATUS (WM_APP + 1)
#define WM_APP_DONE   (WM_APP + 2)
#define WM_APP_FAIL   (WM_APP + 3)

static HINSTANCE g_inst;
static HWND g_hwnd, g_status;
static CRITICAL_SECTION g_lock;
static wchar_t g_statusText[1024];
static wchar_t g_errorText[2048];
static volatile LONG g_finished;
static int g_updateFlag;
static wchar_t g_selfPath[MAX_PATH];
static wchar_t g_dataDir[MAX_PATH], g_logDir[MAX_PATH], g_logPath[MAX_PATH];
static wchar_t g_installDir[MAX_PATH], g_installPath[MAX_PATH], g_updatesDir[MAX_PATH];
static ver_t g_selfVer, g_installedVer;
static int g_haveInstalled;

/* ---------------- logging & paths ---------------- */

static void log_line(const char *msg)
{
    CreateDirectoryW(g_dataDir, NULL);
    CreateDirectoryW(g_logDir, NULL);
    SYSTEMTIME st;
    GetLocalTime(&st);
    char line[2048];
    _snprintf(line, sizeof(line), "%04u-%02u-%02u %02u:%02u:%02u  Installer: %s\r\n",
        (unsigned)st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, msg ? msg : "");
    HANDLE h = CreateFileW(g_logPath, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
        OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h != INVALID_HANDLE_VALUE)
    {
        DWORD wr;
        WriteFile(h, line, (DWORD)strlen(line), &wr, NULL);
        CloseHandle(h);
    }
}

static void log_w(const wchar_t *msg)
{
    char buf[2048];
    WideCharToMultiByte(CP_UTF8, 0, msg ? msg : L"", -1, buf, (int)sizeof(buf), NULL, NULL);
    log_line(buf);
}

static void mkdir_p(const wchar_t *path)
{
    wchar_t buf[MAX_PATH];
    wcsncpy(buf, path, MAX_PATH - 1);
    buf[MAX_PATH - 1] = 0;
    for (wchar_t *p = buf; *p; p++)
    {
        if (*p == L'/' ) *p = L'\\';
    }
    wchar_t *p = buf;
    if (p[0] && p[1] == L':') p += 2;
    if (*p == L'\\') p++;
    for (; *p; p++)
    {
        if (*p == L'\\')
        {
            *p = 0;
            CreateDirectoryW(buf, NULL);
            *p = L'\\';
        }
    }
    CreateDirectoryW(buf, NULL);
}

static int same_path(const wchar_t *a, const wchar_t *b)
{
    wchar_t fa[MAX_PATH], fb[MAX_PATH];
    if (!GetFullPathNameW(a, MAX_PATH, fa, NULL) || !GetFullPathNameW(b, MAX_PATH, fb, NULL))
        return 0;
    size_t na = wcslen(fa), nb = wcslen(fb);
    while (na > 0 && (fa[na - 1] == L'\\' || fa[na - 1] == L'/')) fa[--na] = 0;
    while (nb > 0 && (fb[nb - 1] == L'\\' || fb[nb - 1] == L'/')) fb[--nb] = 0;
    return _wcsicmp(fa, fb) == 0;
}

static void format_ver_w(const ver_t *v, wchar_t *out, size_t cap)
{
    char t[64];
    format_ver(v, t, sizeof(t));
    MultiByteToWideChar(CP_UTF8, 0, t, -1, out, (int)cap);
}

static ver_t file_ver(const wchar_t *path)
{
    ver_t v = { {0, 0, 0, 0}, 0 };
    DWORD h = 0, sz = GetFileVersionInfoSizeW(path, &h);
    if (!sz) return v;
    void *buf = malloc(sz);
    if (!buf) return v;
    if (GetFileVersionInfoW(path, 0, sz, buf))
    {
        VS_FIXEDFILEINFO *fi = NULL;
        UINT len = 0;
        if (VerQueryValueW(buf, L"\\", (void **)&fi, &len) && fi && fi->dwSignature == 0xFEEF04BD)
        {
            v.n[0] = (int)HIWORD(fi->dwFileVersionMS);
            v.n[1] = (int)LOWORD(fi->dwFileVersionMS);
            v.n[2] = (int)HIWORD(fi->dwFileVersionLS);
            v.n[3] = (int)LOWORD(fi->dwFileVersionLS);
            v.ok = 1;
        }
    }
    free(buf);
    return v;
}

/* ---------------- UI ---------------- */

static void set_status(const wchar_t *msg)
{
    log_w(msg);
    EnterCriticalSection(&g_lock);
    wcsncpy(g_statusText, msg, 1023);
    g_statusText[1023] = 0;
    LeaveCriticalSection(&g_lock);
    if (g_hwnd) PostMessageW(g_hwnd, WM_APP_STATUS, 0, 0);
}

static void fail(const wchar_t *msg)
{
    log_w(msg);
    EnterCriticalSection(&g_lock);
    wcsncpy(g_errorText, msg, 2047);
    g_errorText[2047] = 0;
    LeaveCriticalSection(&g_lock);
    if (g_hwnd) PostMessageW(g_hwnd, WM_APP_FAIL, 0, 0);
    else MessageBoxW(NULL, msg, L"Steam LZX Tray", MB_OK | MB_ICONERROR);
}

static LRESULT CALLBACK wnd_proc(HWND hwnd, UINT msg, WPARAM w, LPARAM l)
{
    switch (msg)
    {
    case WM_CREATE:
    {
        HWND t = CreateWindowExW(0, L"STATIC", L"Starting...",
            WS_CHILD | WS_VISIBLE | SS_LEFT,
            16, 16, 420, 120, hwnd, (HMENU)1, g_inst, NULL);
        g_status = t;
        return 0;
    }
    case WM_APP_STATUS:
    {
        wchar_t buf[1024];
        EnterCriticalSection(&g_lock);
        wcsncpy(buf, g_statusText, 1023);
        buf[1023] = 0;
        LeaveCriticalSection(&g_lock);
        if (g_status) SetWindowTextW(g_status, buf);
        return 0;
    }
    case WM_APP_DONE:
        if (g_status) SetWindowTextW(g_status, L"Done.");
        InterlockedExchange(&g_finished, 1);
        SetTimer(hwnd, 1, 800, NULL);
        return 0;
    case WM_APP_FAIL:
    {
        wchar_t buf[2048];
        EnterCriticalSection(&g_lock);
        wcsncpy(buf, g_errorText, 2047);
        buf[2047] = 0;
        LeaveCriticalSection(&g_lock);
        if (g_status) SetWindowTextW(g_status, buf);
        InterlockedExchange(&g_finished, 1);
        MessageBoxW(hwnd, buf, L"Steam LZX Tray", MB_OK | MB_ICONERROR);
        DestroyWindow(hwnd);
        return 0;
    }
    case WM_TIMER:
        KillTimer(hwnd, 1);
        DestroyWindow(hwnd);
        return 0;
    case WM_CLOSE:
        if (!g_finished) return 0; /* don't abort a handoff mid-flight */
        DestroyWindow(hwnd);
        return 0;
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, w, l);
}

static int create_ui(void)
{
    WNDCLASSEXW wc = { sizeof(wc) };
    wc.lpfnWndProc = wnd_proc;
    wc.hInstance = g_inst;
    wc.hCursor = LoadCursor(NULL, IDC_ARROW);
    wc.hbrBackground = (HBRUSH)(COLOR_WINDOW + 1);
    wc.lpszClassName = L"SteamLZXTrayInstaller";
    wc.hIcon = LoadIconW(g_inst, MAKEINTRESOURCEW(101));
    if (!wc.hIcon) wc.hIcon = LoadIcon(NULL, IDI_APPLICATION);
    if (!RegisterClassExW(&wc)) return 0;

    int sw = GetSystemMetrics(SM_CXSCREEN), sh = GetSystemMetrics(SM_CYSCREEN);
    int ww = 460, wh = 180;
    g_hwnd = CreateWindowExW(WS_EX_APPWINDOW, wc.lpszClassName, L"Steam LZX Tray",
        WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
        (sw - ww) / 2, (sh - wh) / 2, ww, wh, NULL, NULL, g_inst, NULL);
    if (!g_hwnd) return 0;
    ShowWindow(g_hwnd, SW_SHOW);
    UpdateWindow(g_hwnd);
    return 1;
}

/* ---------------- .NET 8 Desktop Runtime (x64) ---------------- */

static int dir_has_desktop_8(const wchar_t *dir)
{
    wchar_t find[MAX_PATH];
    _snwprintf(find, MAX_PATH, L"%s\\*", dir);
    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW(find, &fd);
    if (h == INVALID_HANDLE_VALUE) return 0;
    int ok = 0;
    do
    {
        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) continue;
        if (fd.cFileName[0] == L'.') continue;
        /* 8.x... */
        if (fd.cFileName[0] == L'8' && fd.cFileName[1] == L'.') { ok = 1; break; }
    } while (FindNextFileW(h, &fd));
    FindClose(h);
    return ok;
}

static int registry_has_desktop_8(void)
{
    HKEY k = NULL;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE,
        L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64\\sharedfx\\Microsoft.WindowsDesktop.App",
        0, KEY_READ | KEY_WOW64_64KEY, &k) != ERROR_SUCCESS)
        return 0;
    int ok = 0;
    wchar_t name[256];
    DWORD i, nlen, typ;
    for (i = 0;; i++)
    {
        nlen = 256;
        if (RegEnumKeyExW(k, i, name, &nlen, NULL, NULL, NULL, NULL) != ERROR_SUCCESS) break;
        if (name[0] == L'8' && name[1] == L'.') { ok = 1; break; }
    }
    if (!ok)
    {
        for (i = 0;; i++)
        {
            nlen = 256;
            typ = 0;
            if (RegEnumValueW(k, i, name, &nlen, NULL, &typ, NULL, NULL) != ERROR_SUCCESS) break;
            if (name[0] == L'8' && name[1] == L'.') { ok = 1; break; }
        }
    }
    RegCloseKey(k);
    return ok;
}

static int has_desktop_runtime_8_x64(void)
{
    wchar_t pf[MAX_PATH], dir[MAX_PATH];
    if (GetEnvironmentVariableW(L"ProgramFiles", pf, MAX_PATH) == 0)
        wcscpy(pf, L"C:\\Program Files");
    _snwprintf(dir, MAX_PATH, L"%s\\dotnet\\shared\\Microsoft.WindowsDesktop.App", pf);
    if (dir_has_desktop_8(dir)) return 1;
    return registry_has_desktop_8();
}

/* ---------------- SHA256 ---------------- */

static int sha256_file(const wchar_t *path, char out_hex[65])
{
    out_hex[0] = 0;
    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) return 0;
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_HASH_HANDLE hash = NULL;
    int ok = 0;
    UCHAR digest[32];
    DWORD objLen = 0, cb = 0;
    PUCHAR obj = NULL;
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, NULL, 0) != 0) goto done;
    if (BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, (PUCHAR)&objLen, sizeof(objLen), &cb, 0) != 0) goto done;
    obj = (PUCHAR)malloc(objLen);
    if (!obj) goto done;
    if (BCryptCreateHash(alg, &hash, obj, objLen, NULL, 0, 0) != 0) goto done;
    UCHAR buf[64 * 1024];
    DWORD n;
    for (;;)
    {
        if (!ReadFile(f, buf, sizeof(buf), &n, NULL)) goto done;
        if (n == 0) break;
        if (BCryptHashData(hash, buf, n, 0) != 0) goto done;
    }
    if (BCryptFinishHash(hash, digest, 32, 0) != 0) goto done;
    static const char *hex = "0123456789abcdef";
    for (int i = 0; i < 32; i++)
    {
        out_hex[i * 2] = hex[digest[i] >> 4];
        out_hex[i * 2 + 1] = hex[digest[i] & 0xf];
    }
    out_hex[64] = 0;
    ok = 1;
done:
    if (hash) BCryptDestroyHash(hash);
    if (alg) BCryptCloseAlgorithmProvider(alg, 0);
    free(obj);
    CloseHandle(f);
    return ok;
}

/* ---------------- HTTP ---------------- */

static wchar_t g_ua[128];

static void set_ua(void)
{
    char v[64];
    format_ver(&g_selfVer, v, sizeof(v));
    char ua[128];
    snprintf(ua, sizeof(ua), "SteamLZXTray-installer/%s", v);
    MultiByteToWideChar(CP_UTF8, 0, ua, -1, g_ua, 128);
}

static int http_get(const wchar_t *url, char **outBody, size_t *outLen, wchar_t *linkHdr, size_t linkCap, const wchar_t *destFile, DWORD *statusOut)
{
    if (statusOut) *statusOut = 0;
    if (outBody) { *outBody = NULL; }
    if (outLen) *outLen = 0;
    if (linkHdr && linkCap) linkHdr[0] = 0;

    URL_COMPONENTS uc;
    memset(&uc, 0, sizeof(uc));
    uc.dwStructSize = sizeof(uc);
    wchar_t host[256], path[2048], extra[512];
    uc.lpszHostName = host; uc.dwHostNameLength = 256;
    uc.lpszUrlPath = path; uc.dwUrlPathLength = 2048;
    uc.lpszExtraInfo = extra; uc.dwExtraInfoLength = 512;
    if (!WinHttpCrackUrl(url, 0, 0, &uc)) return 0;

    wchar_t fullpath[2560];
    _snwprintf(fullpath, 2560, L"%s%s", path, extra[0] ? extra : L"");

    DWORD policy = WINHTTP_OPTION_REDIRECT_POLICY_ALWAYS;
    HINTERNET sess = WinHttpOpen(g_ua, WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
        WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!sess) return 0;
    WinHttpSetOption(sess, WINHTTP_OPTION_REDIRECT_POLICY, &policy, sizeof(policy));
    HINTERNET con = WinHttpConnect(sess, host, uc.nPort, 0);
    if (!con) { WinHttpCloseHandle(sess); return 0; }
    DWORD flags = (uc.nScheme == INTERNET_SCHEME_HTTPS) ? WINHTTP_FLAG_SECURE : 0;
    HINTERNET req = WinHttpOpenRequest(con, L"GET", fullpath, NULL, WINHTTP_NO_REFERER,
        WINHTTP_DEFAULT_ACCEPT_TYPES, flags);
    if (!req) { WinHttpCloseHandle(con); WinHttpCloseHandle(sess); return 0; }
    WinHttpAddRequestHeaders(req,
        L"Accept: application/vnd.github+json, application/octet-stream, */*\r\n"
        L"X-GitHub-Api-Version: 2022-11-28",
        (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD);
    int ok = 0;
    if (WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0)
        && WinHttpReceiveResponse(req, NULL))
    {
        DWORD status = 0, slen = sizeof(status);
        WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            WINHTTP_HEADER_NAME_BY_INDEX, &status, &slen, WINHTTP_NO_HEADER_INDEX);
        if (statusOut) *statusOut = status;
        if (linkHdr && linkCap)
        {
            DWORD ls = (DWORD)((linkCap - 1) * sizeof(wchar_t));
            if (!WinHttpQueryHeaders(req, WINHTTP_QUERY_CUSTOM, L"Link", linkHdr, &ls, WINHTTP_NO_HEADER_INDEX))
                linkHdr[0] = 0;
            else
                linkHdr[ls / sizeof(wchar_t)] = 0;
        }
        if (status >= 200 && status < 300)
        {
            HANDLE outf = INVALID_HANDLE_VALUE;
            char *mem = NULL;
            size_t cap = 0, used = 0;
            if (destFile)
            {
                outf = CreateFileW(destFile, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
                if (outf == INVALID_HANDLE_VALUE) goto done_read;
            }
            for (;;)
            {
                DWORD avail = 0, n = 0;
                if (!WinHttpQueryDataAvailable(req, &avail)) break;
                if (avail == 0) { ok = 1; break; }
                if (avail > 1024 * 1024) avail = 1024 * 1024;
                char *chunk = (char *)malloc(avail);
                if (!chunk) break;
                if (!WinHttpReadData(req, chunk, avail, &n) || n == 0) { free(chunk); break; }
                if (destFile)
                {
                    DWORD wr;
                    if (!WriteFile(outf, chunk, n, &wr, NULL) || wr != n) { free(chunk); break; }
                }
                else
                {
                    if (used + n + 1 > cap)
                    {
                        size_t nc = cap ? cap * 2 : 64 * 1024;
                        while (nc < used + n + 1) nc *= 2;
                        char *nb = (char *)realloc(mem, nc);
                        if (!nb) { free(chunk); free(mem); mem = NULL; break; }
                        mem = nb; cap = nc;
                    }
                    memcpy(mem + used, chunk, n);
                    used += n;
                    mem[used] = 0;
                }
                free(chunk);
            }
            if (destFile && outf != INVALID_HANDLE_VALUE) CloseHandle(outf);
            if (!destFile && mem && ok)
            {
                if (outBody) *outBody = mem;
                else free(mem);
                if (outLen) *outLen = used;
            }
            else if (!destFile) free(mem);
        }
    }
done_read:
    WinHttpCloseHandle(req);
    WinHttpCloseHandle(con);
    WinHttpCloseHandle(sess);
    return ok;
}


/* 1: success. 0: failed after every retry (network trouble; worth trying again later). -1: the server says the file
 * is gone (404/410); not retried, the caller moves on to the next candidate. */
static int http_get_retry(const wchar_t *url, char **outBody, size_t *outLen, wchar_t *linkHdr, size_t linkCap, const wchar_t *destFile)
{
    DWORD delay = 500;
    for (int attempt = 1; attempt <= 12; attempt++)
    {
        if (attempt > 1)
        {
            char m[160];
            snprintf(m, sizeof(m), "retrying network request (attempt %d/12, waiting %u ms)", attempt, (unsigned)delay);
            log_line(m);
            Sleep(delay);
            if (delay < 30000) delay *= 2;
        }
        if (outBody) *outBody = NULL;
        DWORD status = 0;
        if (http_get(url, outBody, outLen, linkHdr, linkCap, destFile, &status)) return 1;
        if (outBody && *outBody) { free(*outBody); *outBody = NULL; }
        if (destFile) DeleteFileW(destFile);
        if (status == 404 || status == 410) return -1;
    }
    return 0;
}

/* ---------------- processes, releases ---------------- */

/* Starts another installer. With wait, returns its exit code; without, 0 once started. -1 if it could not start. */
static int launch_other_installer(const wchar_t *path, int updateFlag, int wait)
{
    wchar_t dir[MAX_PATH];
    wcsncpy(dir, path, MAX_PATH - 1);
    dir[MAX_PATH - 1] = 0;
    wchar_t *slash = wcsrchr(dir, L'\\');
    if (!slash) slash = wcsrchr(dir, L'/');
    if (slash) *slash = 0;
    else wcscpy(dir, L".");
    wchar_t cmd[MAX_PATH + 40];
    if (updateFlag)
        _snwprintf(cmd, MAX_PATH + 40, L"\"%s\" --update", path);
    else
        _snwprintf(cmd, MAX_PATH + 40, L"\"%s\"", path);
    STARTUPINFOW si;
    memset(&si, 0, sizeof(si));
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi;
    memset(&pi, 0, sizeof(pi));
    if (!CreateProcessW(path, cmd, NULL, NULL, FALSE, 0, NULL, dir, &si, &pi))
        return -1;
    DWORD code = 0;
    if (wait)
    {
        WaitForSingleObject(pi.hProcess, INFINITE);
        if (!GetExitCodeProcess(pi.hProcess, &code)) code = 1;
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return (int)code;
}

static int list_releases(release_t **list, int *count)
{
    *list = NULL;
    *count = 0;
    int cap = 0;
    wchar_t url[2048];
    wcsncpy(url, API_URL, 2047);
    url[2047] = 0;
    int pages = 0;
    while (url[0] && pages < 20)
    {
        pages++;
        char *body = NULL;
        size_t len = 0;
        wchar_t link[4096];
        if (http_get_retry(url, &body, &len, link, 4096, NULL) != 1 || !body)
        {
            free(body);
            return 0;
        }
        parse_page(body, list, count, &cap);
        free(body);
        char linkA[4096], nextA[2048];
        WideCharToMultiByte(CP_UTF8, 0, link, -1, linkA, (int)sizeof(linkA), NULL, NULL);
        if (!next_page_url_utf8(linkA, nextA, sizeof(nextA))) break;
        MultiByteToWideChar(CP_UTF8, 0, nextA, -1, url, 2048);
    }
    return 1;
}

/* ---------------- files, processes, pipe ---------------- */

/* Waits with no time limit while the destination is locked; a long compression
 * can keep the installed exe busy. Only fails if the source disappears. */
static int copy_with_retry(const wchar_t *src, const wchar_t *dst)
{
    wchar_t tmp[MAX_PATH];
    _snwprintf(tmp, MAX_PATH, L"%s.new", dst);
    DWORD start = GetTickCount(), lastNote = start;
    for (;;)
    {
        if (GetFileAttributesW(src) == INVALID_FILE_ATTRIBUTES) return 0;
        if (CopyFileW(src, tmp, FALSE) && MoveFileExW(tmp, dst, MOVEFILE_REPLACE_EXISTING | MOVEFILE_COPY_ALLOWED))
            return 1;
        DWORD err = GetLastError();
        DWORD now = GetTickCount();
        if (now - lastNote >= 30000)
        {
            char m[256];
            snprintf(m, sizeof(m), "install path is busy (error %u); retrying, no time limit (%.1f min)",
                (unsigned)err, (now - start) / 60000.0);
            log_line(m);
            lastNote = now;
        }
        Sleep(500);
    }
}

static ULONGLONG cpu_time(HANDLE p)
{
    FILETIME c, e, k, u;
    if (!GetProcessTimes(p, &c, &e, &k, &u)) return 0;
    ULARGE_INTEGER ku, uu;
    ku.LowPart = k.dwLowDateTime; ku.HighPart = k.dwHighDateTime;
    uu.LowPart = u.dwLowDateTime; uu.HighPart = u.dwHighDateTime;
    return ku.QuadPart + uu.QuadPart;
}

typedef struct { DWORD pid; wchar_t path[MAX_PATH]; HANDLE h; } inst_t;

static int find_instances(int installedOnly, inst_t *out, int cap)
{
    int n = 0;
    DWORD me = GetCurrentProcessId();
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return 0;
    PROCESSENTRY32W pe = { sizeof(pe) };
    if (Process32FirstW(snap, &pe))
    {
        do
        {
            if (pe.th32ProcessID == me) continue;
            if (_wcsicmp(pe.szExeFile, L"SteamLZXTray.exe") != 0) continue;
            HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE | SYNCHRONIZE | PROCESS_QUERY_INFORMATION, FALSE, pe.th32ProcessID);
            if (!h) continue;
            wchar_t path[MAX_PATH] = {0};
            DWORD psz = MAX_PATH;
            if (!QueryFullProcessImageNameW(h, 0, path, &psz)) { CloseHandle(h); continue; }
            if (installedOnly && !same_path(path, g_installPath)) { CloseHandle(h); continue; }
            if (n < cap)
            {
                out[n].pid = pe.th32ProcessID;
                wcsncpy(out[n].path, path, MAX_PATH - 1);
                out[n].h = h;
                n++;
            }
            else CloseHandle(h);
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);
    return n;
}

static void close_inst(inst_t *a, int n)
{
    for (int i = 0; i < n; i++) if (a[i].h) { CloseHandle(a[i].h); a[i].h = NULL; }
}

static void signal_exit(void)
{
    HANDLE ev = OpenEventW(EVENT_MODIFY_STATE, FALSE, EXIT_EVENT);
    if (ev) { SetEvent(ev); CloseHandle(ev); }
}

static void show_running(void)
{
    HANDLE ev = OpenEventW(EVENT_MODIFY_STATE, FALSE, SHOW_EVENT);
    if (ev) { SetEvent(ev); CloseHandle(ev); return; }
    if (GetFileAttributesW(g_installPath) != INVALID_FILE_ATTRIBUTES)
    {
        wchar_t cmd[MAX_PATH + 32];
        _snwprintf(cmd, MAX_PATH + 32, L"\"%s\" --tray", g_installPath);
        STARTUPINFOW si = { sizeof(si) };
        PROCESS_INFORMATION pi;
        if (CreateProcessW(g_installPath, cmd, NULL, NULL, FALSE, 0, NULL, g_installDir, &si, &pi))
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }
}

static int start_installed(int isUpdate)
{
    wchar_t cmd[MAX_PATH + 80];
    _snwprintf(cmd, MAX_PATH + 80, L"\"%s\" --tray --post-install=%s",
        g_installPath, isUpdate ? L"update" : L"install");
    STARTUPINFOW si = { sizeof(si) };
    PROCESS_INFORMATION pi;
    if (!CreateProcessW(g_installPath, cmd, NULL, NULL, FALSE, 0, NULL, g_installDir, &si, &pi))
        return 0;
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 1;
}

/* Wait with no deadline. Kill the installed copy only if it uses no CPU for 15 minutes. */
static void stop_running_instance(void)
{
    signal_exit();
    DWORD start = GetTickCount();
    DWORD lastNote = start;
    ULONGLONG lastCpu[16];
    DWORD stallStart[16];
    int haveCpu = 0;
    for (;;)
    {
        inst_t inst[16];
        int n = find_instances(1, inst, 16);
        if (n == 0) { close_inst(inst, n); break; }
        DWORD now = GetTickCount();
        if (!haveCpu)
        {
            for (int i = 0; i < n && i < 16; i++)
            {
                lastCpu[i] = cpu_time(inst[i].h);
                stallStart[i] = now;
            }
            haveCpu = 1;
        }
        else
        {
            for (int i = 0; i < n && i < 16; i++)
            {
                ULONGLONG c = cpu_time(inst[i].h);
                if (c != lastCpu[i]) { lastCpu[i] = c; stallStart[i] = now; }
                else if (now - stallStart[i] >= 15 * 60 * 1000)
                {
                    char m[256];
                    snprintf(m, sizeof(m), "installed copy pid %u used no CPU for 15 minutes; terminating hung process", (unsigned)inst[i].pid);
                    log_line(m);
                    TerminateProcess(inst[i].h, 1);
                }
            }
        }
        if (now - lastNote >= 30000)
        {
            char m[256];
            snprintf(m, sizeof(m), "waiting for the old copy to finish its current file and exit... (%.1f min, no time limit)",
                (now - start) / 60000.0);
            log_line(m);
            lastNote = now;
        }
        close_inst(inst, n);
        Sleep(250);
    }
    inst_t other[16];
    int no = find_instances(0, other, 16);
    for (int i = 0; i < no; i++)
    {
        char m[512], path[MAX_PATH];
        WideCharToMultiByte(CP_UTF8, 0, other[i].path, -1, path, (int)sizeof(path), NULL, NULL);
        snprintf(m, sizeof(m), "another copy is still running from %s (pid %u); not touching it", path, (unsigned)other[i].pid);
        log_line(m);
    }
    close_inst(other, no);
}

static int utf8_write(HANDLE h, const char *s)
{
    DWORD wr;
    return WriteFile(h, s, (DWORD)strlen(s), &wr, NULL);
}

static int pipe_request(const char *request, char *reply, size_t replyCap, DWORD connectMs, DWORD readMs)
{
    reply[0] = 0;
    wchar_t user[128], alnum[128];
    if (GetEnvironmentVariableW(L"USERNAME", user, 128) == 0) wcscpy(user, L"user");
    int j = 0;
    for (int i = 0; user[i] && j < 127; i++)
        if (iswalnum(user[i])) alnum[j++] = user[i];
    alnum[j] = 0;
    DWORD sid = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sid);
    wchar_t name[256];
    _snwprintf(name, 256, L"\\\\.\\pipe\\SteamLZXTray.Link.v1.%s.%u", alnum, sid);

    DWORD until = GetTickCount() + connectMs;
    HANDLE h = INVALID_HANDLE_VALUE;
    while (GetTickCount() < until)
    {
        h = CreateFileW(name, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
        if (h != INVALID_HANDLE_VALUE) break;
        WaitNamedPipeW(name, 200);
        Sleep(100);
    }
    if (h == INVALID_HANDLE_VALUE) return 0;
    DWORD mode = PIPE_READMODE_BYTE;
    SetNamedPipeHandleState(h, &mode, NULL, NULL);
    char line[1024];
    snprintf(line, sizeof(line), "%s\r\n", request);
    if (!utf8_write(h, line)) { CloseHandle(h); return 0; }

    DWORD start = GetTickCount();
    size_t used = 0;
    while (used + 1 < replyCap && GetTickCount() - start < readMs)
    {
        DWORD avail = 0, n = 0;
        if (!PeekNamedPipe(h, NULL, 0, NULL, &avail, NULL)) break;
        if (avail == 0) { Sleep(20); continue; }
        if (!ReadFile(h, reply + used, (DWORD)(replyCap - 1 - used), &n, NULL) || n == 0) break;
        used += n;
        reply[used] = 0;
        if (strchr(reply, '\n')) break;
    }
    CloseHandle(h);
    /* trim CR/LF */
    for (char *q = reply; *q; q++)
        if (*q == '\r' || *q == '\n') { *q = 0; break; }
    return reply[0] != 0;
}

static int pipe_hello(char *reply, size_t cap)
{
    char v[64], req[128];
    format_ver(&g_selfVer, v, sizeof(v));
    snprintf(req, sizeof(req), "HELLO %s", v);
    /* The running copy may be between pipe instances; keep trying for two minutes. */
    return pipe_request(req, reply, cap, 120000, 30000);
}

static int pipe_staged(const ver_t *ver, const wchar_t *dir, char *reply, size_t cap)
{
    char v[64], d[MAX_PATH], req[MAX_PATH + 80];
    format_ver(ver, v, sizeof(v));
    WideCharToMultiByte(CP_UTF8, 0, dir, -1, d, (int)sizeof(d), NULL, NULL);
    snprintf(req, sizeof(req), "STAGED %s %s", v, d);
    DWORD delay = 500;
    for (int attempt = 1; attempt <= 24; attempt++)
    {
        if (!pipe_request(req, reply, cap, 30000, 30000))
        {
            reply[0] = 0;
            return 0;
        }
        if (_stricmp(reply, "Busy") != 0) return 1;
        char m[128];
        snprintf(m, sizeof(m), "running copy is busy; retrying STAGED (attempt %d/24)", attempt);
        log_line(m);
        Sleep(delay);
        if (delay < 8000) delay *= 2;
    }
    return 1;
}

static int write_text_utf8(const wchar_t *path, const char *text)
{
    HANDLE h = CreateFileW(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return 0;
    DWORD wr;
    BOOL ok = WriteFile(h, text, (DWORD)strlen(text), &wr, NULL);
    CloseHandle(h);
    return ok;
}

static int utf8_to_wide(const char *s, wchar_t *out, size_t cap)
{
    return MultiByteToWideChar(CP_UTF8, 0, s, -1, out, (int)cap) > 0;
}

/* ---------------- main work ---------------- */

static int do_install(const wchar_t *payload, int isUpdate)
{
    set_status(isUpdate
        ? L"Waiting for the running copy to finish its current file..."
        : L"Installing...");
    stop_running_instance();
    set_status(L"Copying the new build into place...");
    mkdir_p(g_installDir);
    if (!copy_with_retry(payload, g_installPath))
    {
        fail(L"Could not copy the new build into the install folder (the file may be locked). See the log for details.");
        if (g_updateFlag && GetFileAttributesW(g_installPath) != INVALID_FILE_ATTRIBUTES)
        {
            log_line("update failed; restarting the existing installed copy");
            wchar_t cmd[MAX_PATH + 32];
            _snwprintf(cmd, MAX_PATH + 32, L"\"%s\" --tray", g_installPath);
            STARTUPINFOW si = { sizeof(si) };
            PROCESS_INFORMATION pi;
            if (CreateProcessW(g_installPath, cmd, NULL, NULL, FALSE, 0, NULL, g_installDir, &si, &pi))
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
        return 0;
    }
    set_status(L"Starting Steam LZX Tray...");
    if (!start_installed(isUpdate || g_haveInstalled))
    {
        fail(L"The new build was copied into place, but it could not be started.");
        return 0;
    }
    log_line("started installed copy; exiting");
    return 1;
}

static int stage_for_handoff(const wchar_t *payload, const char *hash, const ver_t *ver, wchar_t *dirOut)
{
    char vs[64];
    format_ver(ver, vs, sizeof(vs));
    wchar_t vw[64];
    format_ver_w(ver, vw, 64);
    _snwprintf(dirOut, MAX_PATH, L"%s\\%s", g_updatesDir, vw);
    mkdir_p(dirOut);
    wchar_t dest[MAX_PATH];
    _snwprintf(dest, MAX_PATH, L"%s\\SteamLZXTray.exe", dirOut);
    /* Don't overwrite ourselves if we happen to be that file. */
    if (!same_path(payload, dest))
    {
        wchar_t part[MAX_PATH];
        _snwprintf(part, MAX_PATH, L"%s.part", dest);
        if (!CopyFileW(payload, part, FALSE)) return 0;
        char got[65];
        if (!sha256_file(part, got) || !hex_eq(got, hash))
        {
            DeleteFileW(part);
            return 0;
        }
        if (!MoveFileExW(part, dest, MOVEFILE_REPLACE_EXISTING))
        {
            DeleteFileW(part);
            return 0;
        }
    }
    char sums[128];
    snprintf(sums, sizeof(sums), "%s  SteamLZXTray.exe\n", hash);
    wchar_t sumsPath[MAX_PATH];
    _snwprintf(sumsPath, MAX_PATH, L"%s\\SHA256SUMS.txt", dirOut);
    if (!write_text_utf8(sumsPath, sums)) return 0;
    char m[256];
    snprintf(m, sizeof(m), "staged and verified in updates\\%s (SHA256 %s)", vs, hash);
    log_line(m);
    return 1;
}

/* Comments field of an exe's version resource (the app stamps "flavor=..." there), as UTF-8; "" if none. */
static void exe_comments(const wchar_t *path, char *out, size_t cap)
{
    out[0] = 0;
    DWORD h = 0, sz = GetFileVersionInfoSizeW(path, &h);
    if (!sz) return;
    void *buf = malloc(sz);
    if (!buf) return;
    if (GetFileVersionInfoW(path, 0, sz, buf))
    {
        struct { WORD lang, cp; } *tr = NULL;
        UINT len = 0;
        wchar_t key[64];
        wchar_t *val = NULL;
        UINT vlen = 0;
        if (VerQueryValueW(buf, L"\\VarFileInfo\\Translation", (void **)&tr, &len) && tr && len >= 4)
            _snwprintf(key, 64, L"\\StringFileInfo\\%04x%04x\\Comments", tr->lang, tr->cp);
        else
            wcscpy(key, L"\\StringFileInfo\\040904b0\\Comments");
        if (VerQueryValueW(buf, key, (void **)&val, &vlen) && val && vlen)
            WideCharToMultiByte(CP_UTF8, 0, val, -1, out, (int)cap, NULL, NULL);
    }
    free(buf);
}

/* Which build to install. An installed copy keeps its flavor (a withframework copy stays withframework); the .NET 8
 * Desktop Runtime check decides only for a fresh install or a copy with no flavor stamp. A noframework copy on a PC
 * whose runtime is gone gets withframework, since noframework could not start there. */
static int choose_lite(void)
{
    set_status(L"Checking for the .NET 8 Desktop Runtime...");
    int runtime = has_desktop_runtime_8_x64();
    int kept = FLAVOR_UNKNOWN;
    if (g_haveInstalled)
    {
        char comments[256];
        exe_comments(g_installPath, comments, sizeof(comments));
        kept = flavor_from_stamp(comments);
    }
    int lite;
    if (kept == FLAVOR_FULL) { lite = 0; log_line("installed copy is withframework; keeping that flavor"); }
    else if (kept == FLAVOR_LITE && runtime) { lite = 1; log_line("installed copy is noframework; keeping that flavor"); }
    else if (kept == FLAVOR_LITE) { lite = 0; log_line("installed copy is noframework but the Desktop Runtime is missing; using withframework"); }
    else { lite = runtime; log_line(lite ? "no installed flavor; Desktop Runtime found, using noframework (lite)" : "no installed flavor; Desktop Runtime not found, using withframework (full)"); }
    set_status(lite ? L"Using the lite build (the .NET 8 Desktop Runtime is installed)." : L"Using the full build (the .NET runtime is included).");
    return lite;
}

static char *read_small_file(const wchar_t *path)
{
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return NULL;
    DWORD sz = GetFileSize(h, NULL), rd = 0;
    char *text = (sz == INVALID_FILE_SIZE || sz > (1u << 20)) ? NULL : (char *)malloc(sz + 1);
    if (text && ReadFile(h, text, sz, &rd, NULL)) text[rd] = 0;
    else { free(text); text = NULL; }
    CloseHandle(h);
    return text;
}

/* Download one candidate and its SHA256SUMS.txt into the payload paths and check it. 1: usable. -1: permanently
 * unusable (gone, hash never matches, no usable version, would downgrade, or the same installer as this one); the
 * caller moves on. 0: network trouble after all retries. */
static int fetch_candidate(const candidate_t *c, const wchar_t *payload, const wchar_t *sumsPath, char actual[65], ver_t *payloadVer)
{
    char exeUrl[1024], sumsUrl[1024];
    wchar_t wurl[2048];
    char m[256];
    if (!asset_url(c->rel, c->exe, exeUrl, sizeof(exeUrl)) || !asset_url(c->rel, SUMS_NAME, sumsUrl, sizeof(sumsUrl))) return -1;
    int verified = 0, network = 0;
    for (int attempt = 1; attempt <= 5 && !verified; attempt++)
    {
        if (attempt > 1)
        {
            snprintf(m, sizeof(m), "%s from %s did not verify; retrying (%d/5)", c->exe, c->rel->tag, attempt);
            log_line(m);
        }
        utf8_to_wide(exeUrl, wurl, 2048);
        int r = http_get_retry(wurl, NULL, NULL, NULL, 0, payload);
        if (r < 0) { snprintf(m, sizeof(m), "%s is missing from %s (404); skipping it", c->exe, c->rel->tag); log_line(m); return -1; }
        if (r == 0) { network = 1; break; }
        utf8_to_wide(sumsUrl, wurl, 2048);
        r = http_get_retry(wurl, NULL, NULL, NULL, 0, sumsPath);
        if (r < 0) { snprintf(m, sizeof(m), "SHA256SUMS.txt is missing from %s (404); skipping it", c->rel->tag); log_line(m); return -1; }
        if (r == 0) { network = 1; break; }
        set_status(L"Verifying the download...");
        char *sums = read_small_file(sumsPath);
        char expect[65];
        int listed = sums && hash_of_sums(sums, c->exe, expect);
        free(sums);
        if (listed && sha256_file(payload, actual) && hex_eq(actual, expect)) verified = 1;
    }
    if (network) return 0;
    if (!verified) { snprintf(m, sizeof(m), "%s from %s never matched SHA256SUMS.txt; skipping it", c->exe, c->rel->tag); log_line(m); return -1; }

    *payloadVer = file_ver(payload);
    if (!payloadVer->ok) { snprintf(m, sizeof(m), "%s from %s has no usable version resource; skipping it", c->exe, c->rel->tag); log_line(m); return -1; }
    if (g_haveInstalled && cmp_ver(payloadVer, &g_installedVer) < 0)
    {
        snprintf(m, sizeof(m), "%s from %s is older than the installed copy; skipping it", c->exe, c->rel->tag);
        log_line(m);
        return -1;
    }
    if (c->installer)
    {
        char selfHash[65];
        if (!sha256_file(g_selfPath, selfHash) || hex_eq(actual, selfHash) || cmp_ver(payloadVer, &g_selfVer) <= 0)
        {
            snprintf(m, sizeof(m), "installer from %s is not newer than this one; skipping it", c->rel->tag);
            log_line(m);
            return -1;
        }
    }
    return 1;
}

static DWORD WINAPI worker(LPVOID unused)
{
    (void)unused;
    char vbuf[64];
    format_ver(&g_selfVer, vbuf, sizeof(vbuf));
    char startm[256];
    snprintf(startm, sizeof(startm), "started (%s) from installer role%s", vbuf, g_updateFlag ? " (--update)" : "");
    log_line(startm);

    if (g_haveInstalled && cmp_ver(&g_selfVer, &g_installedVer) < 0)
    {
        set_status(L"A newer version is already installed. Nothing was changed.");
        if (!g_updateFlag) show_running();
        /* --update of an older installer: leave the running/installed copy alone. */
        if (g_hwnd) PostMessageW(g_hwnd, WM_APP_DONE, 0, 0);
        return 0;
    }
    /* Already at this version and not mid-handoff: just show the app. */
    if (!g_updateFlag && g_haveInstalled && cmp_ver(&g_selfVer, &g_installedVer) == 0)
    {
        set_status(L"This version is already installed.");
        show_running();
        if (g_hwnd) PostMessageW(g_hwnd, WM_APP_DONE, 0, 0);
        return 0;
    }

    int lite = choose_lite();

    release_t *rels = NULL;
    int nrel = 0;
    if (!list_releases(&rels, &nrel) || nrel == 0)
    {
        free(rels);
        fail(L"Could not list GitHub releases. Check your internet connection and try again.");
        return 1;
    }

    /* Never pick anything at or below the installed copy (during --update it is older and waiting). */
    const ver_t *floor = (g_haveInstalled && g_installedVer.ok) ? &g_installedVer : NULL;
    candidate_t cands[64];
    int ncand = build_candidates(rels, nrel, &g_selfVer, floor, lite, cands, 64);

    wchar_t tmpDir[MAX_PATH], payload[MAX_PATH], sumsPath[MAX_PATH];
    _snwprintf(tmpDir, MAX_PATH, L"%s\\.payload-%u", g_updatesDir, (unsigned)GetCurrentProcessId());
    mkdir_p(tmpDir);
    _snwprintf(payload, MAX_PATH, L"%s\\payload.exe", tmpDir);
    _snwprintf(sumsPath, MAX_PATH, L"%s\\SHA256SUMS.txt", tmpDir);

    /* Try each candidate in order; a missing or broken one (404, bad hash, wrong version) is skipped. */
    const candidate_t *chosen = NULL;
    int transient = 0;
    char actual[65];
    ver_t payloadVer = { {0, 0, 0, 0}, 0 };
    for (int i = 0; i < ncand && !chosen; i++)
    {
        const candidate_t *c = &cands[i];
        char m[256];
        snprintf(m, sizeof(m), "trying %s from %s%s", c->exe, c->rel->tag, c->installer ? " (installer fallback)" : "");
        log_line(m);
        set_status(c->installer ? L"No usable app build on a newer release. Downloading a newer installer..."
                                : (lite ? L"Downloading the lite build..." : L"Downloading the full build..."));
        int r = fetch_candidate(c, payload, sumsPath, actual, &payloadVer);
        if (r == 1) chosen = c;
        else if (r == 0) transient = 1;
    }
    if (!chosen)
    {
        free(rels);
        if (transient)
        {
            fail(L"Could not download a verified build (network trouble). Nothing was installed. Try again later.");
            return 1;
        }
        fail(L"No release has a usable app build for this copy, and no newer installer is available. Nothing was installed.");
        return EXIT_NOTHING_TO_INSTALL;
    }
    log_line("download verified");

    if (chosen->installer)
    {
        set_status(L"Starting the newer installer...");
        /* With --update, wait and pass its result on to the app that started us. */
        int code = launch_other_installer(payload, g_updateFlag, g_updateFlag);
        free(rels);
        if (code < 0)
        {
            fail(L"The newer installer could not be started. Nothing was installed.");
            if (g_updateFlag && GetFileAttributesW(g_installPath) != INVALID_FILE_ATTRIBUTES)
                show_running();
            return 1;
        }
        char m[128];
        snprintf(m, sizeof(m), "handed off to a newer installer (exit %d)", code);
        log_line(m);
        if (g_hwnd) PostMessageW(g_hwnd, WM_APP_DONE, 0, 0);
        return (DWORD)code;
    }

        /* Manual launch with a running copy that speaks the link: stage the REAL exe
     * and STAGED it, so the running copy's OfferManualStaged checks pass
     * (version, SHA256, Prefer) and it later launches the real app with --update. */
    if (!g_updateFlag)
    {
        char hello[512];
        if (pipe_hello(hello, sizeof(hello)))
        {
            set_status(L"Handing off to the running copy...");
            wchar_t stageDir[MAX_PATH];
            if (!stage_for_handoff(payload, actual, &payloadVer, stageDir))
            {
                free(rels);
                fail(L"Could not stage the new build for the running copy.");
                return 1;
            }
            char reply[256] = {0};
            if (!pipe_staged(&payloadVer, stageDir, reply, sizeof(reply)))
            {
                free(rels);
                fail(L"The running copy did not accept the staged update.");
                return 1;
            }
            log_line(reply);
            if (_stricmp(reply, "AlreadyNewer") == 0)
            {
                set_status(L"A newer version is already running. Nothing was changed.");
                show_running();
                free(rels);
                if (g_hwnd) PostMessageW(g_hwnd, WM_APP_DONE, 0, 0);
                return 0;
            }
            if (_stricmp(reply, "Started") == 0 || _stricmp(reply, "Replaced") == 0)
            {
                set_status(L"Handed off to the running copy. It will finish its current file, then install.");
                free(rels);
                if (g_hwnd) PostMessageW(g_hwnd, WM_APP_DONE, 0, 0);
                return 0;
            }
            /* Busy or Invalid: fall through to install ourselves if we can. */
            char m[256];
            snprintf(m, sizeof(m), "STAGED reply %s; installing directly", reply);
            log_line(m);
        }
    }

    int isUpdate = g_updateFlag || g_haveInstalled;
    int ok = do_install(payload, isUpdate);
    free(rels);
    if (ok && g_hwnd) PostMessageW(g_hwnd, WM_APP_DONE, 0, 0);
    return ok ? 0 : 1;
}

static void init_paths(void)
{
    wchar_t la[MAX_PATH];
    if (GetEnvironmentVariableW(L"LOCALAPPDATA", la, MAX_PATH) == 0)
        wcscpy(la, L"C:\\Users\\Default\\AppData\\Local");
    _snwprintf(g_dataDir, MAX_PATH, L"%s\\SteamLZXTray", la);
    _snwprintf(g_logDir, MAX_PATH, L"%s\\logs", g_dataDir);
    _snwprintf(g_logPath, MAX_PATH, L"%s\\SteamLZXTray.log", g_logDir);
    _snwprintf(g_installDir, MAX_PATH, L"%s\\Programs\\SteamLZXTray", la);
    _snwprintf(g_installPath, MAX_PATH, L"%s\\SteamLZXTray.exe", g_installDir);
    _snwprintf(g_updatesDir, MAX_PATH, L"%s\\updates", g_dataDir);
    GetModuleFileNameW(NULL, g_selfPath, MAX_PATH);
    g_selfVer = file_ver(g_selfPath);
    if (GetFileAttributesW(g_installPath) != INVALID_FILE_ATTRIBUTES)
    {
        g_installedVer = file_ver(g_installPath);
        g_haveInstalled = g_installedVer.ok;
    }
}

static int has_flag(const wchar_t *flag)
{
    const wchar_t *cmd = GetCommandLineW();
    size_t n = wcslen(flag);
    for (const wchar_t *p = cmd; *p; p++)
    {
        if (_wcsnicmp(p, flag, n) != 0) continue;
        wchar_t before = (p == cmd) ? L' ' : p[-1];
        wchar_t after = p[n];
        if ((before == L' ' || before == L'	' || before == L'"') &&
            (after == 0 || after == L' ' || after == L'	' || after == L'"'))
            return 1;
    }
    return 0;
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE prev, PWSTR cmd, int show)
{
    (void)prev; (void)show; (void)cmd;
    g_inst = inst;
    InitializeCriticalSection(&g_lock);
    init_paths();
    set_ua();
    g_updateFlag = has_flag(L"--update");

    if (!create_ui())
    {
        fail(L"Could not open the installer window.");
        DeleteCriticalSection(&g_lock);
        return 1;
    }

    HANDLE th = CreateThread(NULL, 0, worker, NULL, 0, NULL);
    if (!th)
    {
        fail(L"Could not start the installer.");
        DeleteCriticalSection(&g_lock);
        return 1;
    }

    MSG msg;
    while (GetMessageW(&msg, NULL, 0, 0) > 0)
    {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    WaitForSingleObject(th, 5000);
    DWORD code = 1;
    GetExitCodeThread(th, &code);
    CloseHandle(th);
    DeleteCriticalSection(&g_lock);
    return (int)code;
}
