/*
 * VRoidDiva loader for DIVA Mod Loader (Hatsune Miku: Project DIVA Mega Mix+).
 *
 * DIVA Mod Loader calls Init() at game start, before the game reads its databases.
 * Init() runs converter\VRoidDivaConverter.exe (no console window), which converts every
 * new or changed .vrm in the mod's "avatars" folder into a module and refreshes the mod's
 * databases. Unchanged avatars are skipped, so later starts take well under a second.
 * While a conversion runs, a small "Converting VRoid avatars..." window is shown.
 *
 * Lip sync: the converter writes each avatar's own mouth blend shapes (A, I, U, E, O) to
 * morph\*.vdm. D3DInit() hooks ID3D11Device::CreateBuffer so the avatar's face vertex buffer is
 * recognised when the game loads it (by its exact vertex positions) and created as an updatable
 * buffer. OnFrame() reads the stock lip bones of every performer wearing an avatar (the game
 * animates them from the song's mouth data), picks the matching blend shapes and rewrites the
 * face vertices with them. The face is deformed only by the avatar's own blend shapes.
 */

#define WIN32_LEAN_AND_MEAN
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#define COBJMACROS
#define CINTERFACE
#include <windows.h>
#include <d3d11.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#include <stdarg.h>
#include <wchar.h>

#include "morph.h"

static HMODULE g_module;
static wchar_t g_mod_dir[MAX_PATH];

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
    wchar_t *mod_dir = g_mod_dir;
    wchar_t game_dir[MAX_PATH], exe[MAX_PATH * 2], avatars[MAX_PATH * 2], cache[MAX_PATH * 2];
    wchar_t command[MAX_PATH * 6];
    STARTUPINFOW startup = {0};
    PROCESS_INFORMATION process = {0};
    HWND splash = NULL;
    DWORD start;

    if (!mod_dir[0] || !GetModuleFileNameW(NULL, game_dir, MAX_PATH))
        return;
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

/* ------------------------------------------------------------------ runtime log */

static void runtime_log(const char *format, ...)
{
    static int lines;
    wchar_t path[MAX_PATH * 2];
    FILE *file;
    va_list args;

    if (lines++ > 500 || !g_mod_dir[0])
        return;
    _snwprintf(path, MAX_PATH * 2, L"%s\\VRoidDiva-runtime.log", g_mod_dir);
    path[MAX_PATH * 2 - 1] = 0;
    file = _wfopen(path, lines == 1 ? L"w" : L"a");
    if (!file)
        return;
    va_start(args, format);
    vfprintf(file, format, args);
    va_end(args);
    fputc('\n', file);
    fclose(file);
}

/* ------------------------------------------------------------------ blend shape files */

static vrd_avatar *g_avatars;
static int g_avatar_count;

static void load_morphs(void)
{
    wchar_t search[MAX_PATH * 2], path[MAX_PATH * 2];
    WIN32_FIND_DATAW data;
    HANDLE find;
    int capacity = 0;

    _snwprintf(search, MAX_PATH * 2, L"%s\\morph\\*.vdm", g_mod_dir);
    search[MAX_PATH * 2 - 1] = 0;
    find = FindFirstFileW(search, &data);
    if (find == INVALID_HANDLE_VALUE)
        return;

    do
    {
        HANDLE file;
        DWORD size, read = 0;
        void *bytes;

        _snwprintf(path, MAX_PATH * 2, L"%s\\morph\\%s", g_mod_dir, data.cFileName);
        path[MAX_PATH * 2 - 1] = 0;
        file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
        if (file == INVALID_HANDLE_VALUE)
            continue;
        size = GetFileSize(file, NULL);
        bytes = size != INVALID_FILE_SIZE && size > 0 ? malloc(size) : NULL;
        if (bytes && ReadFile(file, bytes, size, &read, NULL) && read == size)
        {
            if (g_avatar_count == capacity)
            {
                vrd_avatar *grown;
                capacity = capacity ? capacity * 2 : 8;
                grown = (vrd_avatar *)realloc(g_avatars, capacity * sizeof(vrd_avatar));
                if (!grown)
                {
                    free(bytes);
                    CloseHandle(file);
                    break;
                }
                g_avatars = grown;
            }
            if (vrd_load(bytes, size, &g_avatars[g_avatar_count]) == 0)
            {
                runtime_log("loaded %ls: item %d, %u meshes with mouth blend shapes, %u retargeted bones (EX table %u)",
                            data.cFileName, g_avatars[g_avatar_count].item_number, g_avatars[g_avatar_count].mesh_count,
                            g_avatars[g_avatar_count].bone_count, g_avatars[g_avatar_count].table_count);
                g_avatar_count++;
            }
            else
                runtime_log("could not read %ls", data.cFileName);
        }
        free(bytes);
        CloseHandle(file);
    } while (FindNextFileW(find, &data));
    FindClose(find);
}

/* ------------------------------------------------------------------ morphed vertex buffers */

typedef struct tracked_buffer
{
    ID3D11Buffer *buffer;
    vrd_match match;
    size_t begin, end;
    uint8_t *original;
    uint8_t *scratch;
    float applied[VRD_VISEMES];
} tracked_buffer;

static CRITICAL_SECTION g_lock;
static tracked_buffer *g_buffers;
static int g_buffer_count, g_buffer_capacity;
static ID3D11DeviceContext *g_context;
static volatile LONG g_avatar_bound;   /* an avatar mesh buffer is bound to slot 0 */
static volatile LONG g_avatar_draws;   /* draws with it bound since the last report */
static volatile LONG g_total_draws;    /* all draw calls since the last report (checks the hooks work) */
static volatile LONG g_avatar_binds;   /* times an avatar mesh buffer was bound, any slot */
static volatile LONG g_avatar_slot = -1;

typedef HRESULT(STDMETHODCALLTYPE *create_buffer_fn)(ID3D11Device *, const D3D11_BUFFER_DESC *,
                                                     const D3D11_SUBRESOURCE_DATA *, ID3D11Buffer **);
static create_buffer_fn g_create_buffer;

static void track(ID3D11Buffer *buffer, const vrd_match *match, const void *initial)
{
    tracked_buffer *t;
    size_t begin, end;

    vrd_range(match, &begin, &end);
    EnterCriticalSection(&g_lock);
    if (g_buffer_count == g_buffer_capacity)
    {
        int capacity = g_buffer_capacity ? g_buffer_capacity * 2 : 8;
        tracked_buffer *grown = (tracked_buffer *)realloc(g_buffers, capacity * sizeof(tracked_buffer));
        if (!grown)
        {
            LeaveCriticalSection(&g_lock);
            return;
        }
        g_buffers = grown;
        g_buffer_capacity = capacity;
    }

    t = &g_buffers[g_buffer_count];
    memset(t, 0, sizeof(*t));
    t->original = (uint8_t *)malloc(end - begin);
    t->scratch = (uint8_t *)malloc(end - begin);
    if (!t->original || !t->scratch)
    {
        free(t->original);
        free(t->scratch);
        LeaveCriticalSection(&g_lock);
        return;
    }
    memcpy(t->original, (const uint8_t *)initial + begin, end - begin);
    t->buffer = buffer;
    ID3D11Buffer_AddRef(buffer);
    t->match = *match;
    t->begin = begin;
    t->end = end;
    g_buffer_count++;
    LeaveCriticalSection(&g_lock);
}

static HRESULT STDMETHODCALLTYPE hook_create_buffer(ID3D11Device *device, const D3D11_BUFFER_DESC *desc,
                                                    const D3D11_SUBRESOURCE_DATA *initial, ID3D11Buffer **buffer)
{
    vrd_match match;
    D3D11_BUFFER_DESC changed;
    HRESULT result;

    if (g_avatar_count == 0 || !desc || !initial || !initial->pSysMem || !buffer ||
        !(desc->BindFlags & D3D11_BIND_VERTEX_BUFFER) || desc->Usage == D3D11_USAGE_DYNAMIC ||
        desc->Usage == D3D11_USAGE_STAGING ||
        !vrd_find(g_avatars, g_avatar_count, initial->pSysMem, desc->ByteWidth, &match))
        return g_create_buffer(device, desc, initial, buffer);

    /* Our face mesh: create it updatable so its blend shapes can be applied every frame. */
    changed = *desc;
    changed.Usage = D3D11_USAGE_DEFAULT;
    changed.CPUAccessFlags = 0;
    result = g_create_buffer(device, &changed, initial, buffer);
    if (FAILED(result))
        return g_create_buffer(device, desc, initial, buffer);

    track(*buffer, &match, initial->pSysMem);
    runtime_log("face mesh of item %d found in a vertex buffer (%u vertices, stride %u)", match.avatar->item_number,
                match.mesh->vertex_count, (unsigned)match.stride);
    return result;
}

/* ------------------------------------------------------------------ game state (Mega Mix+ 1.03) */

#define GAME_IMAGE_BASE 0x140000000ull
#define ROB_CHARA_ARRAY 0x14175D750ull
#define ROB_CHARA_SIZE 0x8118
#define ROB_CHARA_COUNT 6
#define ROB_CHARA_INDEX 0x10
#define ROB_BONE_DATA 0x28
#define ROB_ITEM_COS 0x40 /* rob_chara_item_cos_data.cos.arr[25]: item numbers worn */
#define ROB_ITEM_COS_COUNT 25
#define ROB_DATA_FLAGS 0x440 /* rob_chara_data.field_0, bit 0: visible */
#define FN_ROB_CHARA_GET_BONE_DATA_MAT 0x1404E2330ull

/* mot_bone_index */
#define BONE_TL_KUTI_D_WJ 0x25
#define BONE_TL_KUTI_L_WJ 0x2F
#define BONE_TL_KUTI_R_WJ 0x35
#define BONE_TL_KUTI_U_WJ 0x37

typedef const float *(__fastcall *get_bone_mat_fn)(void *rob, int bone);

static uintptr_t g_base;
static int g_game_ok = -1;
static get_bone_mat_fn g_get_bone_mat;

static int read_memory(uintptr_t address, void *out, size_t size)
{
    SIZE_T done = 0;
    return ReadProcessMemory(GetCurrentProcess(), (LPCVOID)address, out, size, &done) && done == size;
}

static uintptr_t game_address(unsigned long long address)
{
    return g_base + (uintptr_t)(address - GAME_IMAGE_BASE);
}

static int check_game(void)
{
    MEMORY_BASIC_INFORMATION info;
    int i;

    if (g_game_ok >= 0)
        return g_game_ok;

    g_base = (uintptr_t)GetModuleHandleW(NULL);
    g_game_ok = 0;
    g_get_bone_mat = (get_bone_mat_fn)game_address(FN_ROB_CHARA_GET_BONE_DATA_MAT);

    if (!VirtualQuery((LPCVOID)g_get_bone_mat, &info, sizeof(info)) ||
        !(info.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)))
    {
        runtime_log("lip sync disabled: this game version is not supported");
        return 0;
    }

    for (i = 0; i < ROB_CHARA_COUNT; i++)
    {
        int32_t chara;
        if (!read_memory(game_address(ROB_CHARA_ARRAY) + i * ROB_CHARA_SIZE + ROB_CHARA_INDEX, &chara, 4) ||
            chara < -1 || chara > 9)
        {
            runtime_log("lip sync disabled: this game version is not supported (performer %d)", i);
            return 0;
        }
    }

    g_game_ok = 1;
    return 1;
}

static int bone_position(void *rob, int bone, float out[3])
{
    const float *m = g_get_bone_mat(rob, bone);
    float v[16];
    if (!m || !read_memory((uintptr_t)m, v, sizeof(v)))
        return 0;

    /* Row-vector matrices keep the translation in the last row, column-vector ones in the last column. */
    if (v[3] == 0 && v[7] == 0 && v[11] == 0)
    {
        out[0] = v[12];
        out[1] = v[13];
        out[2] = v[14];
    }
    else
    {
        out[0] = v[3];
        out[1] = v[7];
        out[2] = v[11];
    }
    return 1;
}

static float distance3(const float a[3], const float b[3])
{
    float x = a[0] - b[0], y = a[1] - b[1], z = a[2] - b[2];
    return sqrtf(x * x + y * y + z * z);
}

#define ROB_ITEM_EQUIP 0x30
#define ITEM_EQUIP_OBJECTS 0x10
#define ITEM_EQUIP_OBJECT_SIZE 0x208
#define ITEM_EQUIP_OBJECT_MATS 0x08
#define ITEM_EQUIP_OBJECT_INFO 0x10
#define ITEM_EQUIP_OBJECT_CAN_DISP 0xA0

/* Diagnostics: which objects the performer wears and where the body's first bones are. */
static void log_equipment(uintptr_t rob, uint16_t object_set_id)
{
    uintptr_t equip = 0, objects = 0;
    char line[1024];
    size_t used = 0;
    int slot;

    if (!read_memory(rob + ROB_ITEM_EQUIP, &equip, sizeof(equip)) || !equip ||
        !read_memory(equip + ITEM_EQUIP_OBJECTS, &objects, sizeof(objects)) || !objects)
    {
        runtime_log("  equipment: not readable");
        return;
    }

    used = (size_t)_snprintf(line, sizeof(line), "  equipment (slot:set/object):");
    for (slot = 0; slot < 31; slot++)
    {
        uint16_t info[2];
        if (!read_memory(objects + (uintptr_t)slot * ITEM_EQUIP_OBJECT_SIZE + ITEM_EQUIP_OBJECT_INFO, info, sizeof(info)))
            break;
        if (info[0] == 0xFFFF && info[1] == 0xFFFF)
            continue;
        if (used < sizeof(line) - 1)
            used += (size_t)_snprintf(line + used, sizeof(line) - used, " %d:%u/%u", slot, info[1], info[0]);
    }
    line[sizeof(line) - 1] = 0;
    runtime_log("%s", line);

    /* Every slot holding this mod's object set: visibility, alpha and the EX bone matrices. */
    for (slot = 0; slot < 31; slot++)
    {
        uintptr_t object = objects + (uintptr_t)slot * ITEM_EQUIP_OBJECT_SIZE;
        uint16_t info[2];
        uint8_t can_disp = 0;
        float alpha = 0;
        uint32_t flags = 0;
        uintptr_t vec[2];
        size_t count, i, nan = 0, zero = 0, identity = 0;
        float lo[3] = {1e30f, 1e30f, 1e30f}, hi[3] = {-1e30f, -1e30f, -1e30f};

        if (!read_memory(object + ITEM_EQUIP_OBJECT_INFO, info, sizeof(info)) || info[1] != object_set_id)
            continue;
        read_memory(object + 0xA0, &can_disp, 1);
        read_memory(object + 0x98, &alpha, 4);
        read_memory(object + 0x9C, &flags, 4);
        runtime_log("  slot %d (our object %u): can_disp %u, alpha %.2f, flags 0x%x", slot, info[0], can_disp, alpha, flags);
        {
            uint8_t raw[ITEM_EQUIP_OBJECT_SIZE];
            if (read_memory(object, raw, sizeof(raw)))
            {
                size_t row;
                for (row = 0; row < sizeof(raw); row += 32)
                {
                    char hex[100];
                    size_t b, n = 0;
                    for (b = 0; b < 32 && row + b < sizeof(raw); b++)
                        n += (size_t)_snprintf(hex + n, sizeof(hex) - n, "%02x", raw[row + b]);
                    hex[sizeof(hex) - 1] = 0;
                    runtime_log("    +%03x %s", (unsigned)row, hex);
                }
            }
        }

        {
            static const struct { int offset; const char *name; } vectors[] = {
                {0xC0, "node blocks"}, {0x158, "osage blocks"}, {0x170, "constraint blocks"}, {0x188, "expression blocks"}};
            int v;
            for (v = 0; v < 4; v++)
            {
                if (read_memory(object + vectors[v].offset, vec, sizeof(vec)) && vec[1] >= vec[0])
                    runtime_log("    %s: %u", vectors[v].name, (unsigned)((vec[1] - vec[0]) / sizeof(void *)));
            }
        }

        if (!read_memory(object + 0x108, vec, sizeof(vec)) || vec[1] < vec[0])
            continue;
        count = (vec[1] - vec[0]) / 64;
        for (i = 0; i < count && i < 2048; i++)
        {
            float m[16];
            int k, all_zero = 1;
            if (!read_memory(vec[0] + i * 64, m, sizeof(m)))
                break;
            for (k = 0; k < 16; k++)
            {
                if (!isfinite(m[k]))
                {
                    nan++;
                    break;
                }
                if (m[k] != 0)
                    all_zero = 0;
            }
            zero += all_zero;
            identity += m[0] == 1 && m[5] == 1 && m[10] == 1 && m[1] == 0 && m[2] == 0 && m[3] == 0 && m[4] == 0 &&
                        m[6] == 0 && m[7] == 0 && m[8] == 0 && m[9] == 0 && m[11] == 0;
            for (k = 0; k < 3; k++)
            {
                float t = m[3 + 4 * k];
                if (isfinite(t))
                {
                    if (t < lo[k]) lo[k] = t;
                    if (t > hi[k]) hi[k] = t;
                }
            }
            if (i < 3 || i + 1 == count)
                runtime_log("    ex matrix %u: row0(%.3f %.3f %.3f %.3f) row1(%.3f %.3f %.3f %.3f) row2(%.3f %.3f %.3f %.3f)",
                            (unsigned)i, m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11]);
        }
        runtime_log("    %u identity (unmoved) matrices", (unsigned)identity);
        runtime_log("    %u EX matrices: %u invalid, %u zero, translation x %.2f..%.2f y %.2f..%.2f z %.2f..%.2f", (unsigned)count,
                    (unsigned)nan, (unsigned)zero, lo[0], hi[0], lo[1], hi[1], lo[2], hi[2]);
    }
}

#ifndef VRD_BUILD_ID
#define VRD_BUILD_ID "dev"
#endif

/*
 * Hides the character's base head (slot 1, ATAMA) for a performer wearing an avatar: costumes and
 * head items do not replace it, and the avatar brings its own face. The game's per-object display
 * flag is cleared every frame.
 */
static void hide_base_head(uintptr_t rob, uint16_t object_set_id, int log)
{
    uintptr_t equip = 0, objects = 0, object;
    uint16_t info[2];
    uint8_t can_disp = 0, hidden = 0;

    if (!read_memory(rob + ROB_ITEM_EQUIP, &equip, sizeof(equip)) || !equip ||
        !read_memory(equip + ITEM_EQUIP_OBJECTS, &objects, sizeof(objects)) || !objects)
        return;
    object = objects + 1 * ITEM_EQUIP_OBJECT_SIZE;
    if (!read_memory(object + ITEM_EQUIP_OBJECT_INFO, info, sizeof(info)) || (info[0] == 0xFFFF && info[1] == 0xFFFF) ||
        info[1] == object_set_id || !read_memory(object + ITEM_EQUIP_OBJECT_CAN_DISP, &can_disp, 1))
        return;
    if (can_disp)
        WriteProcessMemory(GetCurrentProcess(), (void *)(object + ITEM_EQUIP_OBJECT_CAN_DISP), &hidden, 1, NULL);
    if (log)
        runtime_log("  base head (slot 1, object %u/%u) hidden", info[1], info[0]);
}

#define ITEM_EQUIP_OBJECT_EX_MATS 0x108 /* std::vector<mat4>: one world matrix per EX name */

/*
 * Mega Mix+ ignores constraint blocks, so the avatar's retargeted bones are computed here, in the
 * body object's EX matrix table, every frame (from the stock bones the game has filled in).
 */
static void retarget_body(uintptr_t rob, vrd_avatar *avatar, int log)
{
    static float *table;
    static size_t capacity;
    uintptr_t equip = 0, objects = 0, vec[2];
    size_t count, b;
    int slot, done;

    if (!avatar->bone_count || !read_memory(rob + ROB_ITEM_EQUIP, &equip, sizeof(equip)) || !equip ||
        !read_memory(equip + ITEM_EQUIP_OBJECTS, &objects, sizeof(objects)) || !objects)
        return;

    for (slot = 0; slot < 31; slot++)
    {
        uintptr_t object = objects + (uintptr_t)slot * ITEM_EQUIP_OBJECT_SIZE;
        uint16_t info[2];
        if (!read_memory(object + ITEM_EQUIP_OBJECT_INFO, info, sizeof(info)) || info[1] != (uint16_t)avatar->object_set_id ||
            info[0] != (uint16_t)avatar->body_object_id)
            continue;
        if (!read_memory(object + ITEM_EQUIP_OBJECT_EX_MATS, vec, sizeof(vec)) || !vec[0] || vec[1] < vec[0])
            return;

        count = (vec[1] - vec[0]) / 64;
        if (count != avatar->table_count)
        {
            if (log)
                runtime_log("  retargeting skipped: the body's EX table has %u entries, %u expected", (unsigned)count,
                            avatar->table_count);
            return;
        }
        if (capacity < count)
        {
            float *grown = (float *)realloc(table, count * 64);
            if (!grown)
                return;
            table = grown;
            capacity = count;
        }
        if (!read_memory(vec[0], table, count * 64))
            return;

        done = vrd_retarget(avatar, table, (uint32_t)count);
        for (b = 0; done > 0 && b < avatar->bone_count; b++)
        {
            uint32_t index = avatar->bones[b].index;
            WriteProcessMemory(GetCurrentProcess(), (void *)(vec[0] + (uintptr_t)index * 64), table + (size_t)index * 16, 64, NULL);
        }
        if (log)
        {
            const float *m = table + (size_t)avatar->bones[0].index * 16;
            runtime_log("  retargeting %d bones in slot %d's EX table (%u entries); first bone at (%.3f, %.3f, %.3f)", done, slot,
                        (unsigned)count, m[3], m[7], m[11]);
        }
        return;
    }

    if (log)
        runtime_log("  retargeting skipped: the body object (%u/%u) is not worn", avatar->object_set_id, avatar->body_object_id);
}

/* Per frame, for every performer wearing an avatar: hide the base head and retarget the body. */
static void update_bodies(void)
{
    int a, i, k;
    for (a = 0; a < g_avatar_count; a++)
    {
        vrd_avatar *avatar = &g_avatars[a];
        for (i = 0; i < ROB_CHARA_COUNT; i++)
        {
            uintptr_t rob = game_address(ROB_CHARA_ARRAY) + (uintptr_t)i * ROB_CHARA_SIZE;
            int32_t chara, items[ROB_ITEM_COS_COUNT];
            uint8_t flags;
            int wears = 0;
            static uint8_t logged[64][ROB_CHARA_COUNT];

            if (!read_memory(rob + ROB_CHARA_INDEX, &chara, 4) || chara != avatar->chara_index ||
                !read_memory(rob + ROB_DATA_FLAGS, &flags, 1) || !(flags & 1) ||
                !read_memory(rob + ROB_ITEM_COS, items, sizeof(items)))
            {
                if (a < 64)
                    logged[a][i] = 0;
                continue;
            }
            for (k = 0; k < ROB_ITEM_COS_COUNT; k++)
                wears |= items[k] == avatar->item_number;
            if (!wears)
            {
                if (a < 64)
                    logged[a][i] = 0;
                continue;
            }

            {
                int log = a < 64 && !logged[a][i];
                if (log)
                    runtime_log("performer %d wears avatar item %d", i, avatar->item_number);
                hide_base_head(rob, (uint16_t)avatar->object_set_id, log);
                retarget_body(rob, avatar, log);
                if (a < 64)
                    logged[a][i] = 1;
            }
        }
    }
}

static int performer_mouth(int index, const vrd_avatar *avatar, float *gap, float *width)
{
    uintptr_t rob = game_address(ROB_CHARA_ARRAY) + (uintptr_t)index * ROB_CHARA_SIZE;
    int32_t chara, items[ROB_ITEM_COS_COUNT];
    uint8_t flags;
    void *bone_data;
    float upper[3], lower[3], left[3], right[3];
    int i, wears = 0;

    if (!read_memory(rob + ROB_CHARA_INDEX, &chara, 4) || chara != avatar->chara_index ||
        !read_memory(rob + ROB_DATA_FLAGS, &flags, 1) || !(flags & 1) ||
        !read_memory(rob + ROB_BONE_DATA, &bone_data, sizeof(bone_data)) || !bone_data ||
        !read_memory(rob + ROB_ITEM_COS, items, sizeof(items)))
        return 0;

    for (i = 0; i < ROB_ITEM_COS_COUNT; i++)
        wears |= items[i] == avatar->item_number;
    if (!wears)
        return 0;

    if (!avatar->on_stage)
    {
        char list[256];
        size_t used = 0;
        for (i = 0; i < ROB_ITEM_COS_COUNT && used < sizeof(list) - 1; i++)
        {
            if (items[i] > 0)
                used += (size_t)_snprintf(list + used, sizeof(list) - used, " %d:%d", i, items[i]);
        }
        list[sizeof(list) - 1] = 0;
        runtime_log("performer %d wears item %d; costume slots (sub_id:item):%s", index, avatar->item_number, list);
        log_equipment(rob, (uint16_t)avatar->object_set_id);
    }

    if (!bone_position((void *)rob, BONE_TL_KUTI_U_WJ, upper) || !bone_position((void *)rob, BONE_TL_KUTI_D_WJ, lower) ||
        !bone_position((void *)rob, BONE_TL_KUTI_L_WJ, left) || !bone_position((void *)rob, BONE_TL_KUTI_R_WJ, right))
        return 0;

    *gap = distance3(upper, lower);
    *width = distance3(left, right);
    return 1;
}

static void update_mouths(float dt)
{
    int a, i, k;
    for (a = 0; a < g_avatar_count; a++)
    {
        vrd_avatar *avatar = &g_avatars[a];
        float gap, width;
        int found = 0;

        for (i = 0; i < ROB_CHARA_COUNT && !found; i++)
        {
            if (performer_mouth(i, avatar, &gap, &width))
            {
                vrd_mouth_update(avatar, gap, width, avatar->target);
                found = 1;
            }
        }

        if (!found)
        {
            /* Off stage: relax the mouth and recalibrate for the next song. */
            avatar->mouth.initialized = 0;
            for (k = 0; k < VRD_VISEMES; k++)
                avatar->target[k] = 0;
        }
        if (found && !avatar->on_stage)
            runtime_log("item %d is on stage, lip sync running", avatar->item_number);
        if (found)
        {
            /* Draw diagnostics: how often the avatar's mesh was drawn, for the first reports on stage. */
            static int frames, reports;
            if (++frames >= 300 && reports < 4)
            {
                runtime_log("last %d frames: %ld draw calls in total; avatar mesh buffer bound %ld times (last slot %ld), "
                            "drawn %ld times (%d tracked buffers)",
                            frames, InterlockedExchange(&g_total_draws, 0), InterlockedExchange(&g_avatar_binds, 0),
                            g_avatar_slot, InterlockedExchange(&g_avatar_draws, 0), g_buffer_count);
                frames = 0;
                reports++;
            }
        }
        avatar->on_stage = found;
        vrd_smooth(avatar->weights, avatar->target, dt);
    }
}

static void update_buffers(void)
{
    int b, k;

    EnterCriticalSection(&g_lock);
    for (b = 0; b < g_buffer_count; b++)
    {
        tracked_buffer *t = &g_buffers[b];
        const float *weights = t->match.avatar->weights;
        float change = 0;
        ULONG references;

        /* The game released its object: drop ours too. */
        ID3D11Buffer_AddRef(t->buffer);
        references = ID3D11Buffer_Release(t->buffer);
        if (references <= 1)
        {
            ID3D11Buffer_Release(t->buffer);
            free(t->original);
            free(t->scratch);
            g_buffers[b] = g_buffers[--g_buffer_count];
            b--;
            continue;
        }

        for (k = 0; k < VRD_VISEMES; k++)
            change += fabsf(weights[k] - t->applied[k]);
        if (change < 0.002f)
            continue;

        {
            D3D11_BOX box;
            vrd_apply(&t->match, t->original, t->scratch, weights);
            box.left = (UINT)t->begin;
            box.right = (UINT)t->end;
            box.top = 0;
            box.bottom = 1;
            box.front = 0;
            box.back = 1;
            ID3D11DeviceContext_UpdateSubresource(g_context, (ID3D11Resource *)t->buffer, 0, &box, t->scratch, 0, 0);
            memcpy(t->applied, weights, sizeof(t->applied));
        }
    }
    LeaveCriticalSection(&g_lock);
}

/* ------------------------------------------------------------------ crash report */

/* Writes "module+offset" for an address, e.g. "DivaMegaMix.exe+0x4E2330". */
static void describe_address(uintptr_t address, char *out, size_t size)
{
    HMODULE module = NULL;
    wchar_t path[MAX_PATH];
    const wchar_t *name;

    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            (LPCWSTR)address, &module) || !module || !GetModuleFileNameW(module, path, MAX_PATH))
    {
        _snprintf(out, size, "0x%llx", (unsigned long long)address);
        out[size - 1] = 0;
        return;
    }
    name = wcsrchr(path, L'\\');
    name = name ? name + 1 : path;
    _snprintf(out, size, "%ls+0x%llx", name, (unsigned long long)(address - (uintptr_t)module));
    out[size - 1] = 0;
}

static int is_code_address(uintptr_t address)
{
    MEMORY_BASIC_INFORMATION info;
    HMODULE module;
    if (address < 0x10000 || !VirtualQuery((LPCVOID)address, &info, sizeof(info)) || info.State != MEM_COMMIT ||
        !(info.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)))
        return 0;
    return GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                              (LPCWSTR)address, &module);
}

/*
 * Logs serious exceptions (with where they happened and the likely callers) to
 * VRoidDiva-runtime.log, so a crash can be traced to the game, a database or this DLL.
 */
static LONG CALLBACK crash_handler(EXCEPTION_POINTERS *exception)
{
    static volatile LONG reported;
    DWORD code = exception->ExceptionRecord->ExceptionCode;
    char where[512], line[2048];
    size_t used;
    int i, found;

    if (code != EXCEPTION_ACCESS_VIOLATION && code != EXCEPTION_ILLEGAL_INSTRUCTION && code != EXCEPTION_PRIV_INSTRUCTION &&
        code != EXCEPTION_INT_DIVIDE_BY_ZERO && code != EXCEPTION_STACK_OVERFLOW && code != EXCEPTION_ARRAY_BOUNDS_EXCEEDED &&
        code != 0xC0000409 /* stack buffer overrun / fail fast */ && code != 0xC0000374 /* heap corruption */ &&
        code != 0xE06D7363 /* C++ exception */)
        return EXCEPTION_CONTINUE_SEARCH;
    if (InterlockedIncrement(&reported) > 4)
        return EXCEPTION_CONTINUE_SEARCH;

    describe_address((uintptr_t)exception->ExceptionRecord->ExceptionAddress, where, sizeof(where));
    if (code == EXCEPTION_ACCESS_VIOLATION && exception->ExceptionRecord->NumberParameters >= 2)
        runtime_log("EXCEPTION 0x%08lx at %s (%s address 0x%llx)", code, where,
                    exception->ExceptionRecord->ExceptionInformation[0] == 0 ? "reading" :
                    exception->ExceptionRecord->ExceptionInformation[0] == 1 ? "writing" : "executing",
                    (unsigned long long)exception->ExceptionRecord->ExceptionInformation[1]);
    else
        runtime_log("EXCEPTION 0x%08lx at %s", code, where);

    if (code != EXCEPTION_STACK_OVERFLOW)
    {
        /* Likely callers: code addresses found on the stack. */
        uintptr_t *stack = (uintptr_t *)exception->ContextRecord->Rsp;
        used = (size_t)_snprintf(line, sizeof(line), "  stack:");
        for (i = 0, found = 0; i < 1024 && found < 14; i++)
        {
            uintptr_t value;
            if (!read_memory((uintptr_t)(stack + i), &value, sizeof(value)))
                break;
            if (!is_code_address(value))
                continue;
            describe_address(value, where, sizeof(where));
            if (used < sizeof(line) - 1)
                used += (size_t)_snprintf(line + used, sizeof(line) - used, " %s", where);
            found++;
        }
        line[sizeof(line) - 1] = 0;
        runtime_log("%s", line);
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

/* ------------------------------------------------------------------ draw diagnostics */

typedef void(STDMETHODCALLTYPE *ia_set_vertex_buffers_fn)(ID3D11DeviceContext *, UINT, UINT, ID3D11Buffer *const *,
                                                         const UINT *, const UINT *);
typedef void(STDMETHODCALLTYPE *draw_indexed_fn)(ID3D11DeviceContext *, UINT, UINT, INT);
typedef void(STDMETHODCALLTYPE *draw_indexed_instanced_fn)(ID3D11DeviceContext *, UINT, UINT, UINT, INT, UINT);

static ia_set_vertex_buffers_fn g_ia_set_vertex_buffers;
static draw_indexed_fn g_draw_indexed;
static draw_indexed_instanced_fn g_draw_indexed_instanced;
static volatile LONG g_draw_state_logged;

static int is_tracked(ID3D11Buffer *buffer)
{
    int b, found = 0;
    if (!buffer)
        return 0;
    EnterCriticalSection(&g_lock);
    for (b = 0; b < g_buffer_count && !found; b++)
        found = g_buffers[b].buffer == buffer;
    LeaveCriticalSection(&g_lock);
    return found;
}

static uint8_t g_slot_ours[32];

static void STDMETHODCALLTYPE hook_ia_set_vertex_buffers(ID3D11DeviceContext *context, UINT start, UINT count,
                                                         ID3D11Buffer *const *buffers, const UINT *strides,
                                                         const UINT *offsets)
{
    UINT i;
    LONG any = 0;
    for (i = 0; i < count && start + i < 32; i++)
    {
        int ours = buffers && is_tracked(buffers[i]);
        g_slot_ours[start + i] = (uint8_t)ours;
        if (ours)
        {
            InterlockedIncrement(&g_avatar_binds);
            g_avatar_slot = (LONG)(start + i);
        }
    }
    for (i = 0; i < 32; i++)
        any |= g_slot_ours[i];
    g_avatar_bound = any;
    g_ia_set_vertex_buffers(context, start, count, buffers, strides, offsets);
}

/* The pipeline state of the first draw of an avatar mesh: shows why a drawn mesh would not be visible. */
static void log_draw_state(ID3D11DeviceContext *context, UINT index_count, INT base_vertex)
{
    ID3D11RasterizerState *rs = NULL;
    ID3D11BlendState *bs = NULL;
    ID3D11DepthStencilState *ds = NULL;
    ID3D11RenderTargetView *rtv[8] = {0};
    ID3D11DepthStencilView *dsv = NULL;
    ID3D11VertexShader *vs = NULL;
    ID3D11PixelShader *ps = NULL;
    ID3D11InputLayout *layout = NULL;
    D3D11_VIEWPORT viewport;
    UINT viewports = 1, stencil_ref = 0, mask = 0, targets = 0, i;
    float factor[4];

    runtime_log("avatar mesh draw: %u indices, base vertex %d", index_count, base_vertex);
    ID3D11DeviceContext_RSGetState(context, &rs);
    if (rs)
    {
        D3D11_RASTERIZER_DESC d;
        ID3D11RasterizerState_GetDesc(rs, &d);
        runtime_log("  rasterizer: fill %d, cull %d, front ccw %d, depth clip %d, scissor %d", d.FillMode, d.CullMode,
                    d.FrontCounterClockwise, d.DepthClipEnable, d.ScissorEnable);
        ID3D11RasterizerState_Release(rs);
    }
    else
        runtime_log("  rasterizer: default");

    ID3D11DeviceContext_OMGetBlendState(context, &bs, factor, &mask);
    if (bs)
    {
        D3D11_BLEND_DESC d;
        ID3D11BlendState_GetDesc(bs, &d);
        runtime_log("  blend: enable %d, src %d, dst %d, write mask 0x%x, alpha to coverage %d", d.RenderTarget[0].BlendEnable,
                    d.RenderTarget[0].SrcBlend, d.RenderTarget[0].DestBlend, d.RenderTarget[0].RenderTargetWriteMask,
                    d.AlphaToCoverageEnable);
        ID3D11BlendState_Release(bs);
    }
    else
        runtime_log("  blend: default");

    ID3D11DeviceContext_OMGetDepthStencilState(context, &ds, &stencil_ref);
    if (ds)
    {
        D3D11_DEPTH_STENCIL_DESC d;
        ID3D11DepthStencilState_GetDesc(ds, &d);
        runtime_log("  depth: enable %d, write %d, func %d, stencil %d", d.DepthEnable, d.DepthWriteMask, d.DepthFunc,
                    d.StencilEnable);
        ID3D11DepthStencilState_Release(ds);
    }

    ID3D11DeviceContext_OMGetRenderTargets(context, 8, rtv, &dsv);
    for (i = 0; i < 8; i++)
    {
        if (rtv[i])
        {
            targets++;
            ID3D11RenderTargetView_Release(rtv[i]);
        }
    }
    if (dsv)
        ID3D11DepthStencilView_Release(dsv);

    ID3D11DeviceContext_RSGetViewports(context, &viewports, &viewport);
    ID3D11DeviceContext_VSGetShader(context, &vs, NULL, NULL);
    ID3D11DeviceContext_PSGetShader(context, &ps, NULL, NULL);
    ID3D11DeviceContext_IAGetInputLayout(context, &layout);
    runtime_log("  %u render targets, depth view %d, viewport %.0fx%.0f, vertex shader %p, pixel shader %p, layout %p", targets,
                dsv != NULL, viewports ? viewport.Width : 0.0f, viewports ? viewport.Height : 0.0f, (void *)vs, (void *)ps,
                (void *)layout);
    if (vs)
        ID3D11VertexShader_Release(vs);
    if (ps)
        ID3D11PixelShader_Release(ps);
    if (layout)
        ID3D11InputLayout_Release(layout);
}

static void STDMETHODCALLTYPE hook_draw_indexed(ID3D11DeviceContext *context, UINT count, UINT start, INT base)
{
    InterlockedIncrement(&g_total_draws);
    if (g_avatar_bound)
    {
        InterlockedIncrement(&g_avatar_draws);
        if (InterlockedCompareExchange(&g_draw_state_logged, 1, 0) == 0)
            log_draw_state(context, count, base);
    }
    g_draw_indexed(context, count, start, base);
}

static void STDMETHODCALLTYPE hook_draw_indexed_instanced(ID3D11DeviceContext *context, UINT count, UINT instances, UINT start,
                                                          INT base, UINT start_instance)
{
    InterlockedIncrement(&g_total_draws);
    if (g_avatar_bound)
    {
        InterlockedIncrement(&g_avatar_draws);
        if (InterlockedCompareExchange(&g_draw_state_logged, 1, 0) == 0)
            log_draw_state(context, count, base);
    }
    g_draw_indexed_instanced(context, count, instances, start, base, start_instance);
}

typedef void(STDMETHODCALLTYPE *draw_fn)(ID3D11DeviceContext *, UINT, UINT);
typedef void(STDMETHODCALLTYPE *draw_instanced_fn)(ID3D11DeviceContext *, UINT, UINT, UINT, UINT);
typedef void(STDMETHODCALLTYPE *copy_resource_fn)(ID3D11DeviceContext *, ID3D11Resource *, ID3D11Resource *);
typedef void(STDMETHODCALLTYPE *copy_region_fn)(ID3D11DeviceContext *, ID3D11Resource *, UINT, UINT, UINT, UINT,
                                                ID3D11Resource *, UINT, const D3D11_BOX *);
typedef HRESULT(STDMETHODCALLTYPE *create_srv_fn)(ID3D11Device *, ID3D11Resource *, const D3D11_SHADER_RESOURCE_VIEW_DESC *,
                                                  ID3D11ShaderResourceView **);
static draw_fn g_draw;
static draw_instanced_fn g_draw_instanced;
static copy_resource_fn g_copy_resource;
static copy_region_fn g_copy_region;
static create_srv_fn g_create_srv;

static void STDMETHODCALLTYPE hook_draw(ID3D11DeviceContext *context, UINT count, UINT start)
{
    InterlockedIncrement(&g_total_draws);
    if (g_avatar_bound)
        InterlockedIncrement(&g_avatar_draws);
    g_draw(context, count, start);
}

static void STDMETHODCALLTYPE hook_draw_instanced(ID3D11DeviceContext *context, UINT count, UINT instances, UINT start,
                                                  UINT start_instance)
{
    InterlockedIncrement(&g_total_draws);
    if (g_avatar_bound)
        InterlockedIncrement(&g_avatar_draws);
    g_draw_instanced(context, count, instances, start, start_instance);
}

static void STDMETHODCALLTYPE hook_copy_resource(ID3D11DeviceContext *context, ID3D11Resource *dst, ID3D11Resource *src)
{
    static LONG logged;
    if (is_tracked((ID3D11Buffer *)src) && InterlockedCompareExchange(&logged, 1, 0) == 0)
        runtime_log("avatar mesh buffer copied to another resource (CopyResource)");
    g_copy_resource(context, dst, src);
}

static void STDMETHODCALLTYPE hook_copy_region(ID3D11DeviceContext *context, ID3D11Resource *dst, UINT dst_sub, UINT x, UINT y,
                                               UINT z, ID3D11Resource *src, UINT src_sub, const D3D11_BOX *box)
{
    static LONG logged;
    if (is_tracked((ID3D11Buffer *)src) && InterlockedCompareExchange(&logged, 1, 0) == 0)
        runtime_log("avatar mesh buffer copied to another resource (CopySubresourceRegion)");
    g_copy_region(context, dst, dst_sub, x, y, z, src, src_sub, box);
}

static HRESULT STDMETHODCALLTYPE hook_create_srv(ID3D11Device *device, ID3D11Resource *resource,
                                                 const D3D11_SHADER_RESOURCE_VIEW_DESC *desc, ID3D11ShaderResourceView **view)
{
    if (is_tracked((ID3D11Buffer *)resource))
        runtime_log("shader resource view created on the avatar mesh buffer");
    return g_create_srv(device, resource, desc, view);
}

static void patch_vtable(void **vtable, int index, void *hook, void **original)
{
    DWORD protect;
    if (!VirtualProtect(&vtable[index], sizeof(void *), PAGE_EXECUTE_READWRITE, &protect))
        return;
    *original = vtable[index];
    vtable[index] = hook;
    VirtualProtect(&vtable[index], sizeof(void *), protect, &protect);
}

__declspec(dllexport) void D3DInit(IDXGISwapChain *swap_chain, ID3D11Device *device, ID3D11DeviceContext *context)
{
    void **vtable;
    DWORD protect;
    (void)swap_chain;

    if (g_avatar_count == 0 || !device || !context || g_create_buffer)
        return;

    g_context = context;
    ID3D11DeviceContext_AddRef(context);

    /* ID3D11Device::CreateBuffer is the fourth vtable entry (after IUnknown). */
    vtable = *(void ***)device;
    if (!VirtualProtect(&vtable[3], sizeof(void *), PAGE_EXECUTE_READWRITE, &protect))
        return;
    g_create_buffer = (create_buffer_fn)vtable[3];
    vtable[3] = (void *)hook_create_buffer;
    VirtualProtect(&vtable[3], sizeof(void *), protect, &protect);

    /* Draw diagnostics: ID3D11DeviceContext DrawIndexed (12), IASetVertexBuffers (18), DrawIndexedInstanced (20). */
    vtable = *(void ***)context;
    patch_vtable(vtable, 12, (void *)hook_draw_indexed, (void **)&g_draw_indexed);
    patch_vtable(vtable, 18, (void *)hook_ia_set_vertex_buffers, (void **)&g_ia_set_vertex_buffers);
    patch_vtable(vtable, 20, (void *)hook_draw_indexed_instanced, (void **)&g_draw_indexed_instanced);
    patch_vtable(vtable, 13, (void *)hook_draw, (void **)&g_draw);
    patch_vtable(vtable, 21, (void *)hook_draw_instanced, (void **)&g_draw_instanced);
    patch_vtable(vtable, 46, (void *)hook_copy_region, (void **)&g_copy_region);
    patch_vtable(vtable, 47, (void *)hook_copy_resource, (void **)&g_copy_resource);
    patch_vtable(*(void ***)device, 7, (void *)hook_create_srv, (void **)&g_create_srv);
    runtime_log("lip sync ready for %d avatar(s)", g_avatar_count);
}

__declspec(dllexport) void OnFrame(IDXGISwapChain *swap_chain)
{
    static LARGE_INTEGER frequency, last;
    LARGE_INTEGER now;
    float dt;
    (void)swap_chain;

    static int frames;
    if (frames < 601)
    {
        frames++;
        if (frames == 1)
            runtime_log("first frame drawn");
        else if (frames == 600)
            runtime_log("600 frames drawn");
    }

    if (g_avatar_count == 0 || !g_context || !check_game())
        return;

    QueryPerformanceCounter(&now);
    if (!frequency.QuadPart)
        QueryPerformanceFrequency(&frequency);
    dt = last.QuadPart ? (float)((double)(now.QuadPart - last.QuadPart) / (double)frequency.QuadPart) : 0.016f;
    last = now;

    update_bodies();
    update_mouths(dt);
    if (g_buffer_count > 0)
        update_buffers();
}

__declspec(dllexport) void Init(void)
{
    InitializeCriticalSection(&g_lock);
    if (GetModuleFileNameW(g_module, g_mod_dir, MAX_PATH))
        directory_of(g_mod_dir);
    else
        g_mod_dir[0] = 0;

    run_converter();
    load_morphs();
    runtime_log("Init done (build %s): %d avatar(s) with lip sync data", VRD_BUILD_ID, g_avatar_count);
    AddVectoredExceptionHandler(0, crash_handler);
}
