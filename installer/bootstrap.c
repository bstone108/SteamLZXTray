/* Steam LZX Tray native installer / bootstrapper.
 *
 * No .NET dependency. A small status window shows each step; no menu and no
 * choices. On success the window closes itself. Errors are shown in the window
 * and a message box. Logs append to the app's usual log file.
 *
 * This exe is never the installed app. It detects the .NET 8 Desktop Runtime
 * (x64), downloads SteamLZXTray-noframework.exe (lite) or
 * SteamLZXTray-withframework.exe (full) from the same GitHub release (crawling
 * older still-eligible releases if that asset is missing), verifies SHA256SUMS,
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
#include "../src/asset-names.h"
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
#ifndef SLZX_InstallerExe
#error "src/asset-names.h is missing; generate it from src/AssetNames.txt"
#endif
#define INSTALLER    SLZX_InstallerExe
#define WITH_EXE     SLZX_WithFrameworkExe
#define NO_EXE       SLZX_FrameworkExe
#define LEGACY_NO    SLZX_LegacyFrameworkExe
#define SUMS_NAME    SLZX_SumsName
#define API_URL      L"https://api.github.com/repos/bstone108/SteamLZXTray/releases?per_page=100"
#define WM_APP_STATUS (WM_APP + 1)
#define WM_APP_DONE   (WM_APP + 2)
#define WM_APP_FAIL   (WM_APP + 3)

typedef struct { int n[4]; int ok; } ver_t;
typedef struct {
    char tag[64];
    ver_t ver;
    int draft, pre;
    char names[16][128];
    char urls[16][1024];
    int nassets;
} release_t;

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

static void format_ver(const ver_t *v, char *out, size_t cap)
{
    if (!v || !v->ok) { snprintf(out, cap, "0.0.0.0"); return; }
    snprintf(out, cap, "%d.%02d.%02d.%02d", v->n[0], v->n[1], v->n[2], v->n[3]);
}

static void format_ver_w(const ver_t *v, wchar_t *out, size_t cap)
{
    char t[64];
    format_ver(v, t, sizeof(t));
    MultiByteToWideChar(CP_UTF8, 0, t, -1, out, (int)cap);
}

static int cmp_ver(const ver_t *a, const ver_t *b)
{
    if (!a || !a->ok) return -1;
    if (!b || !b->ok) return 1;
    for (int i = 0; i < 4; i++)
    {
        if (a->n[i] < b->n[i]) return -1;
        if (a->n[i] > b->n[i]) return 1;
    }
    return 0;
}

static ver_t parse_ver(const char *s)
{
    ver_t v = { {0, 0, 0, 0}, 0 };
    if (!s) return v;
    while (*s == ' ' || *s == '\t') s++;
    if (*s == 'v' || *s == 'V') s++;
    /* reject - or + prerelease marks */
    for (const char *q = s; *q; q++)
        if (*q == '-' || *q == '+') return v;
    int n[4] = {0}, parts = 0;
    const char *p = s;
    for (int i = 0; i < 4; i++)
    {
        if (!isdigit((unsigned char)*p)) return v;
        int x = 0;
        while (isdigit((unsigned char)*p))
        {
            x = x * 10 + (*p - '0');
            p++;
        }
        n[i] = x;
        parts++;
        if (i < 3)
        {
            if (*p != '.') return v;
            p++;
        }
    }
    if (*p != 0 && *p != ' ' && *p != '\r' && *p != '\n' && *p != '\t') return v;
    if (parts != 4) return v;
    memcpy(v.n, n, sizeof(n));
    v.ok = 1;
    return v;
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

static int hex_eq(const char *a, const char *b)
{
    if (!a || !b || strlen(a) != 64 || strlen(b) != 64) return 0;
    for (int i = 0; i < 64; i++)
    {
        char ca = a[i], cb = b[i];
        if (ca >= 'A' && ca <= 'F') ca += 32;
        if (cb >= 'A' && cb <= 'F') cb += 32;
        if (ca != cb) return 0;
    }
    return 1;
}

static int hash_of_sums(const char *sums, const char *fileName, char out[65])
{
    out[0] = 0;
    const char *p = sums;
    while (*p)
    {
        const char *eol = p;
        while (*eol && *eol != '\n' && *eol != '\r') eol++;
        while (*p == ' ' || *p == '\t') p++;
        if (*p && *p != '#')
        {
            char hash[65] = {0}, name[256] = {0};
            int hi = 0;
            while (*p && *p != ' ' && *p != '\t' && hi < 64) hash[hi++] = *p++;
            hash[hi] = 0;
            while (*p == ' ' || *p == '\t') p++;
            if (*p == '*') p++;
            /* take file name after optional path */
            const char *start = p;
            while (*p && *p != '\r' && *p != '\n') p++;
            const char *q = p;
            while (q > start && q[-1] != '/' && q[-1] != '\\') q--;
            size_t nl = (size_t)(p - q);
            if (nl >= sizeof(name)) nl = sizeof(name) - 1;
            memcpy(name, q, nl);
            name[nl] = 0;
            /* trim trailing space */
            while (nl > 0 && (name[nl - 1] == ' ' || name[nl - 1] == '\t')) name[--nl] = 0;
            if (hi == 64 && _stricmp(name, fileName) == 0)
            {
                memcpy(out, hash, 65);
                return 1;
            }
        }
        p = eol;
        while (*p == '\r' || *p == '\n') p++;
    }
    return 0;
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

static int http_get(const wchar_t *url, char **outBody, size_t *outLen, wchar_t *linkHdr, size_t linkCap, const wchar_t *destFile)
{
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
        if (http_get(url, outBody, outLen, linkHdr, linkCap, destFile)) return 1;
        if (outBody && *outBody) { free(*outBody); *outBody = NULL; }
        if (destFile) DeleteFileW(destFile);
    }
    return 0;
}

static int next_page_url(const wchar_t *link, wchar_t *out, size_t cap)
{
    out[0] = 0;
    if (!link || !link[0]) return 0;
    /* char version for simpler parse */
    char a[4096];
    WideCharToMultiByte(CP_UTF8, 0, link, -1, a, (int)sizeof(a), NULL, NULL);
    const char *p = a;
    while (*p)
    {
        const char *comma = strchr(p, ',');
        size_t n = comma ? (size_t)(comma - p) : strlen(p);
        char part[2048];
        if (n >= sizeof(part)) n = sizeof(part) - 1;
        memcpy(part, p, n);
        part[n] = 0;
        if (strstr(part, "rel=\"next\"") || strstr(part, "rel=next") || strstr(part, "rel='next'"))
        {
            const char *lt = strchr(part, '<'), *gt = lt ? strchr(lt, '>') : NULL;
            if (lt && gt && gt > lt + 1)
            {
                char url[1024];
                size_t ul = (size_t)(gt - lt - 1);
                if (ul >= sizeof(url)) ul = sizeof(url) - 1;
                memcpy(url, lt + 1, ul);
                url[ul] = 0;
                MultiByteToWideChar(CP_UTF8, 0, url, -1, out, (int)cap);
                return 1;
            }
        }
        p = comma ? comma + 1 : p + n;
    }
    return 0;
}

/* ---------------- JSON releases ---------------- */

static const char *skip_ws(const char *p)
{
    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') p++;
    return p;
}

static const char *skip_value(const char *p);

static const char *skip_string(const char *p)
{
    if (*p != '"') return p;
    p++;
    while (*p && *p != '"')
    {
        if (*p == '\\' && p[1]) p += 2;
        else p++;
    }
    if (*p == '"') p++;
    return p;
}

static const char *skip_value(const char *p)
{
    p = skip_ws(p);
    if (*p == '"') return skip_string(p);
    if (*p == '{')
    {
        int d = 1; p++;
        while (*p && d)
        {
            if (*p == '"') { p = skip_string(p); continue; }
            if (*p == '{') d++;
            else if (*p == '}') d--;
            p++;
        }
        return p;
    }
    if (*p == '[')
    {
        int d = 1; p++;
        while (*p && d)
        {
            if (*p == '"') { p = skip_string(p); continue; }
            if (*p == '[') d++;
            else if (*p == ']') d--;
            p++;
        }
        return p;
    }
    if (*p == 't' || *p == 'f' || *p == 'n' || *p == '-' || isdigit((unsigned char)*p))
    {
        while (*p && *p != ',' && *p != '}' && *p != ']' && *p != ' ' && *p != '\n' && *p != '\r' && *p != '\t') p++;
    }
    return p;
}

static int parse_json_string(const char **pp, char *out, size_t cap)
{
    const char *p = skip_ws(*pp);
    if (*p != '"') return 0;
    p++;
    size_t n = 0;
    while (*p && *p != '"')
    {
        char c;
        if (*p == '\\' && p[1])
        {
            p++;
            switch (*p)
            {
            case 'n': c = '\n'; p++; break;
            case 'r': c = '\r'; p++; break;
            case 't': c = '\t'; p++; break;
            case 'u':
                p++;
                for (int i = 0; i < 4 && *p; i++) p++;
                c = '?';
                break;
            default: c = *p++; break;
            }
        }
        else c = *p++;
        if (n + 1 < cap) out[n++] = c;
    }
    if (*p != '"') return 0;
    out[n] = 0;
    *pp = p + 1;
    return 1;
}

static int json_find_key(const char *obj, const char *key, const char **val)
{
    const char *p = skip_ws(obj);
    if (*p != '{') return 0;
    p++;
    while (*p && *p != '}')
    {
        p = skip_ws(p);
        char name[128];
        if (!parse_json_string(&p, name, sizeof(name))) return 0;
        p = skip_ws(p);
        if (*p != ':') return 0;
        p++;
        p = skip_ws(p);
        if (strcmp(name, key) == 0)
        {
            *val = p;
            return 1;
        }
        p = skip_value(p);
        p = skip_ws(p);
        if (*p == ',') p++;
    }
    return 0;
}

static int json_bool_at(const char *p)
{
    p = skip_ws(p);
    return p[0] == 't' && p[1] == 'r' && p[2] == 'u' && p[3] == 'e';
}

static int parse_release_obj(const char *obj, release_t *r)
{
    memset(r, 0, sizeof(*r));
    const char *v;
    if (json_find_key(obj, "tag_name", &v))
    {
        const char *p = v;
        parse_json_string(&p, r->tag, sizeof(r->tag));
        r->ver = parse_ver(r->tag);
    }
    if (json_find_key(obj, "draft", &v)) r->draft = json_bool_at(v);
    if (json_find_key(obj, "prerelease", &v)) r->pre = json_bool_at(v);
    if (json_find_key(obj, "assets", &v))
    {
        const char *p = skip_ws(v);
        if (*p != '[') return r->ver.ok;
        p++;
        while (*p)
        {
            p = skip_ws(p);
            if (*p == ']') break;
            if (*p == '{')
            {
                const char *start = p;
                p = skip_value(p);
                char name[128] = {0}, url[1024] = {0};
                const char *av;
                if (json_find_key(start, "name", &av))
                {
                    const char *q = av;
                    parse_json_string(&q, name, sizeof(name));
                }
                if (json_find_key(start, "browser_download_url", &av))
                {
                    const char *q = av;
                    parse_json_string(&q, url, sizeof(url));
                }
                if (name[0] && r->nassets < 16)
                {
                    strncpy(r->names[r->nassets], name, 127);
                    strncpy(r->urls[r->nassets], url, 1023);
                    r->nassets++;
                }
                p = skip_ws(p);
                if (*p == ',') p++;
            }
            else break;
        }
    }
    return r->tag[0] != 0;
}

static int parse_page(const char *json, release_t **list, int *count, int *cap)
{
    const char *p = skip_ws(json);
    if (*p != '[') return 0;
    p++;
    while (*p)
    {
        p = skip_ws(p);
        if (*p == ']') break;
        if (*p == '{')
        {
            const char *start = p;
            p = skip_value(p);
            release_t r;
            if (parse_release_obj(start, &r))
            {
                if (*count >= *cap)
                {
                    int nc = *cap ? *cap * 2 : 16;
                    release_t *nb = (release_t *)realloc(*list, (size_t)nc * sizeof(release_t));
                    if (!nb) return 0;
                    *list = nb;
                    *cap = nc;
                }
                (*list)[(*count)++] = r;
            }
            p = skip_ws(p);
            if (*p == ',') p++;
        }
        else break;
    }
    return 1;
}

static int asset_url(const release_t *r, const char *name, char *url, size_t cap)
{
    for (int i = 0; i < r->nassets; i++)
    {
        if (_stricmp(r->names[i], name) == 0)
        {
            strncpy(url, r->urls[i], cap - 1);
            url[cap - 1] = 0;
            return 1;
        }
    }
    return 0;
}

static int has_sums(const release_t *r)
{
    char u[1024];
    return asset_url(r, SUMS_NAME, u, sizeof(u));
}

static const char *pick_flavor_name(const release_t *r, int lite)
{
    static const char *lite_names[] = { NO_EXE, LEGACY_NO, NULL };
    static const char *full_names[] = { WITH_EXE, NULL };
    const char **want = lite ? lite_names : full_names;
    for (int w = 0; want[w]; w++)
        for (int i = 0; i < r->nassets; i++)
            if (_stricmp(r->names[i], want[w]) == 0) return want[w];
    return NULL;
}

/* Prefer this installer's own release's flavor asset; otherwise the newest
 * published release newer than the already-installed copy that has this flavor
 * plus SHA256SUMS. If no flavor asset can be matched, fall back to the newest
 * installer (SteamLZXTray.exe) newer than this one (and newer than the installed
 * app). The caller must refuse to relaunch when that file is the same version
 * or hash as this process. */
static const release_t *pick_flavor_release(const release_t *list, int n, int lite, const ver_t *installed, const char **exeName)
{
    *exeName = NULL;
    const release_t *same = NULL;
    const char *sameName = NULL;
    for (int i = 0; i < n; i++)
    {
        const release_t *r = &list[i];
        if (r->draft || r->pre || !r->ver.ok) continue;
        if (cmp_ver(&r->ver, &g_selfVer) == 0)
        {
            const char *nm = pick_flavor_name(r, lite);
            if (nm && has_sums(r)) { same = r; sameName = nm; break; }
        }
    }
    if (same)
    {
        if (installed && installed->ok && cmp_ver(&same->ver, installed) <= 0) return NULL;
        *exeName = sameName;
        return same;
    }
    const release_t *best = NULL;
    const char *bestName = NULL;
    for (int i = 0; i < n; i++)
    {
        const release_t *r = &list[i];
        if (r->draft || r->pre || !r->ver.ok) continue;
        if (installed && installed->ok && cmp_ver(&r->ver, installed) <= 0) continue;
        const char *nm = pick_flavor_name(r, lite);
        if (!nm || !has_sums(r)) continue;
        if (!best || cmp_ver(&r->ver, &best->ver) > 0) { best = r; bestName = nm; }
    }
    *exeName = bestName;
    return best;
}

static const release_t *pick_newer_installer(const release_t *list, int n, const ver_t *installed, const char **exeName)
{
    *exeName = NULL;
    const release_t *best = NULL;
    for (int i = 0; i < n; i++)
    {
        const release_t *r = &list[i];
        if (r->draft || r->pre || !r->ver.ok) continue;
        if (cmp_ver(&r->ver, &g_selfVer) <= 0) continue;
        if (installed && installed->ok && cmp_ver(&r->ver, installed) <= 0) continue;
        if (!has_sums(r)) continue;
        char u[1024];
        if (!asset_url(r, INSTALLER, u, sizeof(u))) continue;
        if (!best || cmp_ver(&r->ver, &best->ver) > 0) best = r;
    }
    if (best) *exeName = INSTALLER;
    return best;
}

static const release_t *pick_release(const release_t *list, int n, int lite, const ver_t *installed, const char **exeName, int *installerFallback)
{
    *installerFallback = 0;
    const release_t *r = pick_flavor_release(list, n, lite, installed, exeName);
    if (r && *exeName) return r;
    r = pick_newer_installer(list, n, installed, exeName);
    if (r && *exeName) { *installerFallback = 1; return r; }
    return NULL;
}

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
        return 0;
    int ok = 1;
    if (wait)
    {
        WaitForSingleObject(pi.hProcess, INFINITE);
        DWORD code = 1;
        GetExitCodeProcess(pi.hProcess, &code);
        ok = (code == 0);
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return ok;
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
        if (!http_get_retry(url, &body, &len, link, 4096, NULL) || !body)
        {
            free(body);
            return 0;
        }
        parse_page(body, list, count, &cap);
        free(body);
        if (!next_page_url(link, url, 2048)) break;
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

    set_status(L"Checking for the .NET 8 Desktop Runtime...");
    int lite = has_desktop_runtime_8_x64();
    set_status(lite
        ? L"Desktop Runtime found. Downloading the lite build..."
        : L"Desktop Runtime not found. Downloading the full build...");
    log_line(lite ? "using noframework (lite) build" : "using withframework (full) build");

    release_t *rels = NULL;
    int nrel = 0;
    if (!list_releases(&rels, &nrel) || nrel == 0)
    {
        free(rels);
        fail(L"Could not list GitHub releases. Check your internet connection and try again.");
        return 1;
    }

    const ver_t *floor = (g_haveInstalled && g_installedVer.ok) ? &g_installedVer : NULL;
    /* During --update the running copy is older and waiting; still never pick <= installed. */
    const char *exeName = NULL;
    int installerFallback = 0;
    const release_t *rel = pick_release(rels, nrel, lite, floor, &exeName, &installerFallback);
    if (!rel || !exeName)
    {
        free(rels);
        fail(L"No release has the required app build, and no newer installer is available. Nothing was installed.");
        return 1;
    }

    char exeUrl[1024], sumsUrl[1024];
    if (!asset_url(rel, exeName, exeUrl, sizeof(exeUrl)) || !asset_url(rel, SUMS_NAME, sumsUrl, sizeof(sumsUrl)))
    {
        free(rels);
        fail(L"The chosen release is missing a download URL.");
        return 1;
    }

    char pickm[256];
    snprintf(pickm, sizeof(pickm), "chose %s from %s%s", exeName, rel->tag, installerFallback ? " (installer fallback)" : "");
    log_line(pickm);

    wchar_t tmpDir[MAX_PATH], payload[MAX_PATH], sumsPath[MAX_PATH], wurl[2048];
    _snwprintf(tmpDir, MAX_PATH, L"%s\\.payload-%u", g_updatesDir, (unsigned)GetCurrentProcessId());
    mkdir_p(tmpDir);
    _snwprintf(payload, MAX_PATH, L"%s\\payload.exe", tmpDir);
    _snwprintf(sumsPath, MAX_PATH, L"%s\\SHA256SUMS.txt", tmpDir);

    if (installerFallback)
        set_status(L"No matching app build on any newer release. Downloading the newest installer...");
    else
        set_status(lite ? L"Downloading the lite build..." : L"Downloading the full build...");

    int verified = 0;
    char expect[65], actual[65];
    for (int tryDown = 1; tryDown <= 5 && !verified; tryDown++)
    {
        if (tryDown > 1)
        {
            char m[128];
            snprintf(m, sizeof(m), "download did not verify; retrying (%d/5)", tryDown);
            log_line(m);
            set_status(L"Verification failed. Retrying the download...");
        }
        utf8_to_wide(exeUrl, wurl, 2048);
        if (!http_get_retry(wurl, NULL, NULL, NULL, 0, payload))
            continue;
        utf8_to_wide(sumsUrl, wurl, 2048);
        if (!http_get_retry(wurl, NULL, NULL, NULL, 0, sumsPath))
            continue;

        set_status(L"Verifying the download...");
        HANDLE sh = CreateFileW(sumsPath, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (sh == INVALID_HANDLE_VALUE) continue;
        DWORD ssz = GetFileSize(sh, NULL);
        char *sumsText = (char *)malloc((ssz == INVALID_FILE_SIZE ? 0 : ssz) + 1);
        DWORD rd = 0;
        if (!sumsText || !ReadFile(sh, sumsText, ssz, &rd, NULL))
        {
            CloseHandle(sh);
            free(sumsText);
            continue;
        }
        sumsText[rd] = 0;
        CloseHandle(sh);
        if (!hash_of_sums(sumsText, exeName, expect))
        {
            free(sumsText);
            continue;
        }
        free(sumsText);
        if (sha256_file(payload, actual) && hex_eq(actual, expect))
            verified = 1;
    }
    if (!verified)
    {
        free(rels);
        fail(L"The download could not be verified against SHA256SUMS.txt. Nothing was installed.");
        return 1;
    }
    log_line("download verified");

    ver_t payloadVer = file_ver(payload);
    if (!payloadVer.ok)
    {
        free(rels);
        fail(L"The downloaded file has no usable version resource. Nothing was installed.");
        return 1;
    }
    if (g_haveInstalled && cmp_ver(&payloadVer, &g_installedVer) < 0)
    {
        free(rels);
        fail(L"The downloaded build is older than the one already installed. Nothing was changed.");
        return 1;
    }

    if (installerFallback)
    {
        char selfHash[65];
        if (!sha256_file(g_selfPath, selfHash) || hex_eq(actual, selfHash) || cmp_ver(&payloadVer, &g_selfVer) <= 0)
        {
            free(rels);
            fail(L"This installer is already the newest, and no release has the required app build. Nothing was installed.");
            return 1;
        }
        set_status(L"Starting the newer installer...");
        if (!launch_other_installer(payload, g_updateFlag, g_updateFlag ? 1 : 0))
        {
            free(rels);
            fail(L"The newer installer could not be started. Nothing was installed.");
            if (g_updateFlag && GetFileAttributesW(g_installPath) != INVALID_FILE_ATTRIBUTES)
                show_running();
            return 1;
        }
        log_line("handed off to a newer installer");
        free(rels);
        if (g_hwnd) PostMessageW(g_hwnd, WM_APP_DONE, 0, 0);
        return 0;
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
