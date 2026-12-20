/*
 * VRoidDiva loader for DIVA Mod Loader (Hatsune Miku: Project DIVA Mega Mix+).
 *
 * DIVA Mod Loader calls Init() at game start, before the game reads its databases.
 * Init() runs converter\VRoidDivaConverter.exe (no console window), which converts every
 * new or changed .vrm in the mod's "avatars" folder into a module and refreshes the mod's
 * databases. Unchanged avatars are skipped, so later starts take well under a second.
 * While a conversion runs, a small "Converting VRoid avatars..." window is shown.
 */

#define WIN32_LEAN_AND_MEAN
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#include <windows.h>
#include <wchar.h>

static HMODULE g_module;

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
    }
    return TRUE;
}

static void directory_of(wchar_t *path)
{
    wchar_t *slash = wcsrchr(path, L'\\');
    if (!slash)
        slash = wcsrchr(path, L'/');
    if (slash)
        *slash = 0;
}

static int any_file(const wchar_t *directory, const wchar_t *pattern)
{
    wchar_t search[MAX_PATH * 2];
    WIN32_FIND_DATAW data;
    HANDLE find;

    _snwprintf(search, MAX_PATH * 2, L"%s\\%s", directory, pattern);
    search[MAX_PATH * 2 - 1] = 0;
    find = FindFirstFileW(search, &data);
    if (find == INVALID_HANDLE_VALUE)
        return 0;
    FindClose(find);
    return 1;
}

static LRESULT CALLBACK splash_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (message == WM_PAINT)
    {
        PAINTSTRUCT paint;
        RECT rect;
        HDC dc = BeginPaint(window, &paint);
        HFONT font = CreateFontW(-18, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
        HFONT old = (HFONT)SelectObject(dc, font);
        GetClientRect(window, &rect);
        FillRect(dc, &rect, (HBRUSH)GetStockObject(WHITE_BRUSH));
        SetBkMode(dc, TRANSPARENT);
        DrawTextW(dc, L"VRoidDiva\n\nConverting VRoid avatars into modules...\nThis only happens after you add or change a model.",
                  -1, &rect, DT_CENTER | DT_VCENTER | DT_WORDBREAK);
        SelectObject(dc, old);
        DeleteObject(font);
        EndPaint(window, &paint);
        return 0;
    }
    return DefWindowProcW(window, message, wparam, lparam);
}

static HWND show_splash(void)
{
    WNDCLASSW cls = {0};
    int width = 460, height = 170;
    HWND window;

    cls.lpfnWndProc = splash_proc;
    cls.hInstance = g_module;
    cls.hCursor = LoadCursorW(NULL, (LPCWSTR)IDC_WAIT);
    cls.lpszClassName = L"VRoidDivaSplash";
    RegisterClassW(&cls);

    window = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW, cls.lpszClassName, L"VRoidDiva", WS_POPUP | WS_BORDER,
                             (GetSystemMetrics(SM_CXSCREEN) - width) / 2, (GetSystemMetrics(SM_CYSCREEN) - height) / 2,
                             width, height, NULL, NULL, g_module, NULL);
    if (window)
    {
        ShowWindow(window, SW_SHOWNOACTIVATE);
        UpdateWindow(window);
    }
    return window;
}

static void run_converter(void)
{
    wchar_t mod_dir[MAX_PATH], game_dir[MAX_PATH], exe[MAX_PATH * 2], avatars[MAX_PATH * 2], cache[MAX_PATH * 2];
    wchar_t command[MAX_PATH * 6];
    STARTUPINFOW startup = {0};
    PROCESS_INFORMATION process = {0};
    HWND splash = NULL;
    DWORD start;

    if (!GetModuleFileNameW(g_module, mod_dir, MAX_PATH) || !GetModuleFileNameW(NULL, game_dir, MAX_PATH))
        return;
    directory_of(mod_dir);
    directory_of(game_dir);

    _snwprintf(exe, MAX_PATH * 2, L"%s\\converter\\VRoidDivaConverter.exe", mod_dir);
    _snwprintf(avatars, MAX_PATH * 2, L"%s\\avatars", mod_dir);
    _snwprintf(cache, MAX_PATH * 2, L"%s\\cache", mod_dir);
    exe[MAX_PATH * 2 - 1] = avatars[MAX_PATH * 2 - 1] = cache[MAX_PATH * 2 - 1] = 0;

    CreateDirectoryW(avatars, NULL);

    /* Nothing to add and nothing to clean up: skip starting the converter at all. */
    if (!any_file(avatars, L"*.vrm") && !any_file(cache, L"*.json"))
        return;

    if (GetFileAttributesW(exe) == INVALID_FILE_ATTRIBUTES)
    {
        MessageBoxW(NULL, L"VRoidDiva: converter\\VRoidDivaConverter.exe is missing from the mod folder.\n"
                          L"Please extract the whole VRoidDiva folder again.",
                    L"VRoidDiva", MB_ICONWARNING | MB_TOPMOST);
        return;
    }

    _snwprintf(command, MAX_PATH * 6, L"\"%s\" --mod \"%s\" --game \"%s\"", exe, mod_dir, game_dir);
    command[MAX_PATH * 6 - 1] = 0;

    startup.cb = sizeof(startup);
    if (!CreateProcessW(exe, command, NULL, NULL, FALSE, CREATE_NO_WINDOW, NULL, mod_dir, &startup, &process))
        return;

    /* Show the splash only if the converter is actually doing work (cached runs are quick). */
    start = GetTickCount();
    for (;;)
    {
        DWORD wait = MsgWaitForMultipleObjects(1, &process.hProcess, FALSE, 100, QS_ALLINPUT);
        MSG message;

        if (wait == WAIT_OBJECT_0)
            break;

        if (!splash && GetTickCount() - start > 1500)
            splash = show_splash();

        while (PeekMessageW(&message, NULL, 0, 0, PM_REMOVE))
        {
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
    }

    if (splash)
        DestroyWindow(splash);

    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
}

__declspec(dllexport) void Init(void)
{
    run_converter();
}
