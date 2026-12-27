/*
 * VRoidDiva loader for DIVA Mod Loader (Hatsune Miku: Project DIVA Mega Mix+).
 *
 * DIVA Mod Loader calls Init() at game start, before the game reads its databases.
 * Init() runs converter\VRoidDivaConverter.exe (no console window), which converts every
 * new or changed .vrm in the mod's "avatars" folder into a module and refreshes the mod's
 * databases. Unchanged avatars are skipped, so later starts take well under a second.
 * While a conversion runs, a small "Converting VRoid avatars..." window is shown.
 *
 * Face: the converter writes each avatar's own blend shapes (mouth A I U E O, blink, expressions,
 * look) and the stock face at rest to morph\*.vdm. D3DInit() hooks ID3D11Device::CreateBuffer so
 * the avatar's face vertex buffer is recognised when the game loads it (by its exact vertex
 * positions) and created as an updatable buffer. OnFrame() reads the stock face bones of every
 * performer wearing an avatar (lips, eyelids, brows, eyes: the game animates them from the song's
 * mouth, eye and expression data), turns them into the avatar's blend shape weights and rewrites
 * the face vertices. The face is deformed only by the avatar's own blend shapes.
 *
 * Several performers wearing the same avatar share one vertex buffer, so each extra performer gets
 * its own copy of it, and a hook on the game's sub-mesh draw (which records the draw for later)
 * hands that performer's draws its copy, recognised by where the drawn face is.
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
#include "hook.h"

static HMODULE g_module;
static wchar_t g_mod_dir[MAX_PATH];

static volatile LONG g_closing;
static void safe_log(const char *format, ...);

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        /* From here on nothing may wait for a lock: the game's other threads are gone. */
        InterlockedExchange(&g_closing, 1);
        safe_log(reserved ? "game closing (process exit)" : "VRoidDiva.dll unloaded");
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

/*
 * A log writer that takes no lock (no C runtime file, no heap): for the crash handler and for
 * the game closing. The file is opened once at Init and written with WriteFile.
 */
static HANDLE g_safe_log = INVALID_HANDLE_VALUE;

static void open_safe_log(void)
{
    wchar_t path[MAX_PATH * 2];
    if (!g_mod_dir[0])
        return;
    _snwprintf(path, MAX_PATH * 2, L"%s\\VRoidDiva-runtime.log", g_mod_dir);
    path[MAX_PATH * 2 - 1] = 0;
    g_safe_log = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
                             OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
}

static void safe_log(const char *format, ...)
{
    char line[2100];
    int length;
    DWORD written;
    va_list args;
    if (g_safe_log == INVALID_HANDLE_VALUE)
        return;
    va_start(args, format);
    length = _vsnprintf(line, sizeof(line) - 2, format, args);
    va_end(args);
    if (length < 0 || length > (int)sizeof(line) - 2)
        length = (int)sizeof(line) - 2;
    line[length++] = '\n';
    WriteFile(g_safe_log, line, (DWORD)length, &written, NULL);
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
                runtime_log("loaded %ls: item %d, %u meshes with blend shapes (shapes 0x%x), %u stock face bones, eyes %s",
                            data.cFileName, g_avatars[g_avatar_count].item_number, g_avatars[g_avatar_count].mesh_count,
                            g_avatars[g_avatar_count].shape_mask, g_avatars[g_avatar_count].face_bone_count,
                            g_avatars[g_avatar_count].has_eyes ? "turn with the game's eyes" : "not turned");
                {
                    uint32_t m;
                    for (m = 0; m < g_avatars[g_avatar_count].mesh_count; m++)
                        runtime_log("  face mesh %u: %u vertices, %u move (%u with the eyes)", m,
                                    g_avatars[g_avatar_count].meshes[m].vertex_count, g_avatars[g_avatar_count].meshes[m].morph_count,
                                    g_avatars[g_avatar_count].meshes[m].eye_count);
                }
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

#define MAX_MESHES_PER_BUFFER 16
#define ROB_CHARA_COUNT 6
#define DX_BUFFER_SIZE 0x38   /* the game's dx_buffer wrapper */
#define DX_BUFFER_D3D 0x18    /* its ID3D11Buffer* */

/* One face mesh inside a tracked buffer: the bytes it spans, unmorphed and morphed. */
typedef struct tracked_mesh
{
    vrd_match match;
    size_t begin, end;
    uint8_t *original;
    uint8_t *scratch;
} tracked_mesh;

/* A copy of a face buffer for one extra performer wearing the same avatar. */
typedef struct buffer_copy
{
    ID3D11Buffer *buffer;
    int ready;
    int fake_ready;
    uint8_t fake[DX_BUFFER_SIZE]; /* stands in for the game's dx_buffer in this performer's draws */
    void *p_dx;                   /* the game's p_dx_buffer: one pointer, to fake */
    float applied[MAX_MESHES_PER_BUFFER][VRD_STATE];
} buffer_copy;

/*
 * A vertex buffer holding one or more of the avatars' face meshes. Default-usage buffers are
 * updated range by range; dynamic ones (written with Map) are rewritten whole from a copy.
 */
typedef struct tracked_buffer
{
    ID3D11Buffer *buffer;
    D3D11_BUFFER_DESC desc;
    int dynamic;
    size_t size;
    uint8_t *full; /* dynamic only: the whole buffer as created */
    int mesh_count;
    tracked_mesh meshes[MAX_MESHES_PER_BUFFER];
    float applied[MAX_MESHES_PER_BUFFER][VRD_STATE];
    int updates;
    int filled; /* dynamic: the whole buffer has been written once */
    int primary; /* performer whose face the buffer itself shows (-1: none) */
    buffer_copy *copies[ROB_CHARA_COUNT];
    int copy_active[ROB_CHARA_COUNT]; /* this frame */
} tracked_buffer;

static CRITICAL_SECTION g_lock;
static tracked_buffer *g_buffers;
static int g_buffer_count, g_buffer_capacity;
static ID3D11DeviceContext *g_context;
static ID3D11Device *g_device;
static volatile LONG g_shared_active; /* copies in use this frame: the draw hook has work */

typedef HRESULT(STDMETHODCALLTYPE *create_buffer_fn)(ID3D11Device *, const D3D11_BUFFER_DESC *,
                                                     const D3D11_SUBRESOURCE_DATA *, ID3D11Buffer **);
static create_buffer_fn g_create_buffer;

static void free_tracked(tracked_buffer *t)
{
    int i;
    for (i = 0; i < t->mesh_count; i++)
    {
        free(t->meshes[i].original);
        free(t->meshes[i].scratch);
    }
    for (i = 0; i < ROB_CHARA_COUNT; i++)
    {
        if (!t->copies[i])
            continue;
        if (t->copies[i]->buffer)
            ID3D11Buffer_Release(t->copies[i]->buffer);
        /* The copy record itself is kept: the game's recorded draws may still point at its fake. */
    }
    free(t->full);
}

static void track(ID3D11Buffer *buffer, const D3D11_BUFFER_DESC *desc, const vrd_match *matches, int count, const void *initial, size_t size, int dynamic)
{
    tracked_buffer *t;
    int i;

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
    t->desc = *desc;
    t->primary = -1;
    t->dynamic = dynamic;
    t->size = size;
    if (dynamic && !(t->full = (uint8_t *)malloc(size)))
    {
        LeaveCriticalSection(&g_lock);
        return;
    }
    if (dynamic)
        memcpy(t->full, initial, size);

    for (i = 0; i < count && i < MAX_MESHES_PER_BUFFER; i++)
    {
        tracked_mesh *m = &t->meshes[t->mesh_count];
        vrd_range(&matches[i], &m->begin, &m->end);
        if (m->end > size || m->begin >= m->end)
            continue;
        m->original = (uint8_t *)malloc(m->end - m->begin);
        m->scratch = (uint8_t *)malloc(m->end - m->begin);
        if (!m->original || !m->scratch)
        {
            free(m->original);
            free(m->scratch);
            continue;
        }
        memcpy(m->original, (const uint8_t *)initial + m->begin, m->end - m->begin);
        m->match = matches[i];
        t->mesh_count++;
    }

    if (t->mesh_count == 0)
    {
        free_tracked(t);
        LeaveCriticalSection(&g_lock);
        return;
    }

    t->buffer = buffer;
    ID3D11Buffer_AddRef(buffer);
    g_buffer_count++;
    LeaveCriticalSection(&g_lock);
}

static int mesh_index(const vrd_match *match)
{
    return (int)(match->mesh - match->avatar->meshes);
}

static HRESULT STDMETHODCALLTYPE hook_create_buffer(ID3D11Device *device, const D3D11_BUFFER_DESC *desc,
                                                    const D3D11_SUBRESOURCE_DATA *initial, ID3D11Buffer **buffer)
{
    vrd_match matches[MAX_MESHES_PER_BUFFER];
    D3D11_BUFFER_DESC changed;
    HRESULT result;
    int count, dynamic, i;

    if (g_closing || g_avatar_count == 0 || !desc || !initial || !initial->pSysMem || !buffer ||
        !(desc->BindFlags & D3D11_BIND_VERTEX_BUFFER) || desc->Usage == D3D11_USAGE_STAGING)
        return g_create_buffer(device, desc, initial, buffer);

    count = vrd_find_all(g_avatars, g_avatar_count, initial->pSysMem, desc->ByteWidth, matches, MAX_MESHES_PER_BUFFER);
    if (count == 0)
        return g_create_buffer(device, desc, initial, buffer);

    dynamic = desc->Usage == D3D11_USAGE_DYNAMIC;
    if (dynamic)
    {
        result = g_create_buffer(device, desc, initial, buffer);
    }
    else
    {
        /* Make it updatable so the blend shapes can be applied every frame. */
        changed = *desc;
        changed.Usage = D3D11_USAGE_DEFAULT;
        changed.CPUAccessFlags = 0;
        result = g_create_buffer(device, &changed, initial, buffer);
        if (FAILED(result))
            return g_create_buffer(device, desc, initial, buffer);
    }
    if (FAILED(result))
        return result;

    {
        D3D11_BUFFER_DESC used = *desc;
        if (!dynamic)
        {
            used.Usage = D3D11_USAGE_DEFAULT;
            used.CPUAccessFlags = 0;
        }
        track(*buffer, &used, matches, count, initial->pSysMem, desc->ByteWidth, dynamic);
    }
    for (i = 1; i < count; i++)
    {
        if (matches[i].avatar != matches[0].avatar)
            runtime_log("warning: one face matches the face data of items %d and %d (avatars made from the same "
                        "VRoid face, converted before faces were signed); their faces can get mixed up",
                        matches[0].avatar->item_number, matches[i].avatar->item_number);
    }
    for (i = 0; i < count; i++)
        runtime_log("face mesh %d of item %d found in a %s vertex buffer (%u bytes, offset %u, %u vertices, stride %u)",
                    mesh_index(&matches[i]), matches[i].avatar->item_number,
                    dynamic ? "dynamic" : desc->Usage == D3D11_USAGE_IMMUTABLE ? "immutable" : "default",
                    desc->ByteWidth, (unsigned)matches[i].first, matches[i].mesh->vertex_count, (unsigned)matches[i].stride);
    return result;
}

/* ------------------------------------------------------------------ game state (Mega Mix+ 1.03) */

#define GAME_IMAGE_BASE 0x140000000ull
#define ROB_CHARA_ARRAY 0x14175D750ull
#define ROB_CHARA_SIZE 0x8118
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

/* Per frame, for every performer wearing an avatar: hide the base head. */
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
                if (a < 64)
                    logged[a][i] = 1;
            }
        }
    }
}

/* ------------------------------------------------------------------ faces, per performer */

typedef struct performer
{
    vrd_avatar *avatar; /* the avatar this performer wears, or NULL */
    vrd_face face;
    float lips[3];      /* lip centre, to recognise this performer's face draws */
    int have_lips;
    float log_time;
    int log_count;
} performer;

static performer g_performers[ROB_CHARA_COUNT];

/* The avatar a performer wears (NULL if none) and whether the performer is on stage. */
static vrd_avatar *worn_avatar(uintptr_t rob, int index, int log)
{
    int32_t chara, items[ROB_ITEM_COS_COUNT];
    uint8_t flags;
    int a, k;

    if (!read_memory(rob + ROB_CHARA_INDEX, &chara, 4) || !read_memory(rob + ROB_DATA_FLAGS, &flags, 1) || !(flags & 1) ||
        !read_memory(rob + ROB_ITEM_COS, items, sizeof(items)))
        return NULL;
    for (a = 0; a < g_avatar_count; a++)
    {
        if (g_avatars[a].chara_index != chara)
            continue;
        for (k = 0; k < ROB_ITEM_COS_COUNT; k++)
        {
            if (items[k] == g_avatars[a].item_number)
            {
                if (log)
                {
                    char list[256];
                    size_t used = 0;
                    int i;
                    for (i = 0; i < ROB_ITEM_COS_COUNT && used < sizeof(list) - 1; i++)
                    {
                        if (items[i] > 0)
                            used += (size_t)_snprintf(list + used, sizeof(list) - used, " %d:%d", i, items[i]);
                    }
                    list[sizeof(list) - 1] = 0;
                    runtime_log("performer %d wears item %d; costume slots (sub_id:item):%s", index, g_avatars[a].item_number, list);
                    log_equipment(rob, (uint16_t)g_avatars[a].object_set_id);
                }
                return &g_avatars[a];
            }
        }
    }
    return NULL;
}

static int bone_matrix(void *rob, int bone, float out[16])
{
    const float *m = g_get_bone_mat(rob, bone);
    return m && read_memory((uintptr_t)m, out, 16 * sizeof(float));
}

/* Per frame: every performer's face from the game's face bones. */
static void update_faces(float dt)
{
    int i, k;
    for (i = 0; i < ROB_CHARA_COUNT; i++)
    {
        performer *p = &g_performers[i];
        uintptr_t rob = game_address(ROB_CHARA_ARRAY) + (uintptr_t)i * ROB_CHARA_SIZE;
        vrd_avatar *avatar = worn_avatar(rob, i, 0);
        vrd_pose pose;

        if (avatar != p->avatar)
        {
            if (avatar)
            {
                worn_avatar(rob, i, 1);
                runtime_log("performer %d is on stage with item %d: face running", i, avatar->item_number);
            }
            memset(&p->face, 0, sizeof(p->face));
            p->avatar = avatar;
            p->log_time = 0;
            p->log_count = 0;
        }
        p->have_lips = 0;
        if (!avatar)
            continue;

        memset(&pose, 0, sizeof(pose));
        pose.have_head = bone_matrix((void *)rob, VRD_BONE_HEAD, pose.head);
        for (k = 0; k < VRD_POSE_BONES; k++)
            pose.have[k] = bone_matrix((void *)rob, (int)vrd_pose_bone_index[k], pose.bones[k]);
        vrd_face_update(&p->face, avatar, &pose, dt);

        {
            float upper[3], lower[3];
            if (bone_position((void *)rob, VRD_BONE_KUTI_U, upper) && bone_position((void *)rob, VRD_BONE_KUTI_D, lower))
            {
                for (k = 0; k < 3; k++)
                    p->lips[k] = (upper[k] + lower[k]) * 0.5f;
                p->have_lips = 1;
            }
        }

        /* The first 15 seconds on stage: what the face bones do and which shapes that gives. */
        if (p->log_count < 15)
        {
            p->log_time += dt;
            if (p->log_time >= 1.0f)
            {
                const float *g = p->face.signal, *w = p->face.weights;
                p->log_time = 0;
                p->log_count++;
                runtime_log("  performer %d face: lips gap %.4f width %.4f; lids %.2f/%.2f rad, lashes %+.4f/%+.4f m, rims %+.4f/%+.4f m; "
                            "corners %+.4f; brows %+.4f; eyes %+.2f/%+.2f rad -> A %.2f I %.2f U %.2f E %.2f O %.2f "
                            "blink %.2f L %.2f R %.2f happy %.2f angry %.2f sad %.2f relaxed %.2f surprised %.2f",
                            i, g[VRD_SIG_GAP], g[VRD_SIG_WIDTH], g[VRD_SIG_LID_ANGLE_L], g[VRD_SIG_LID_ANGLE_R],
                            g[VRD_SIG_LASH_L], g[VRD_SIG_LASH_R], g[VRD_SIG_RIM_L], g[VRD_SIG_RIM_R],
                            g[VRD_SIG_SMILE] - g[VRD_SIG_FROWN], g[VRD_SIG_BROW_UP] - g[VRD_SIG_BROW_DOWN],
                            g[VRD_SIG_YAW], g[VRD_SIG_PITCH], w[VRD_A], w[VRD_I], w[VRD_U], w[VRD_E], w[VRD_O],
                            w[VRD_BLINK], w[VRD_BLINK_L], w[VRD_BLINK_R], w[VRD_HAPPY], w[VRD_ANGRY], w[VRD_SAD],
                            w[VRD_RELAXED], w[VRD_SURPRISED]);
                if (p->log_count == 1)
                {
                    char found[128];
                    size_t used = 0;
                    for (k = 0; k < VRD_POSE_BONES && used < sizeof(found) - 6; k++)
                        used += (size_t)_snprintf(found + used, sizeof(found) - used, "%c", pose.have[k] ? '+' : '-');
                    found[sizeof(found) - 1] = 0;
                    runtime_log("  performer %d face bones from the game (eyes, lids, rims, lashes, brows, lips): head %s, %s; "
                                "eye vertices %s", i, pose.have_head ? "yes" : "no", found, avatar->has_eyes ? "yes" : "no");
                }
            }
        }
    }
}

/* The first performer wearing the avatar shows on the buffer itself; -1 if nobody wears it. */
static int primary_performer(const vrd_avatar *avatar)
{
    int i;
    for (i = 0; i < ROB_CHARA_COUNT; i++)
    {
        if (g_performers[i].avatar == avatar)
            return i;
    }
    return -1;
}

static const float g_no_weights[VRD_STATE];

static const float *weights_for(int performer_index)
{
    return performer_index >= 0 ? g_performers[performer_index].face.weights : g_no_weights;
}

static int weights_changed(const float *a, const float *b)
{
    int k;
    for (k = 0; k < VRD_STATE; k++)
    {
        if (fabsf(a[k] - b[k]) >= 0.002f)
            return 1;
    }
    return 0;
}

/* Writes one performer's face into a default-usage buffer, mesh range by mesh range. */
static void write_ranges(tracked_buffer *t, ID3D11Buffer *target, const float *weights)
{
    int i;
    for (i = 0; i < t->mesh_count; i++)
    {
        tracked_mesh *m = &t->meshes[i];
        D3D11_BOX box;
        vrd_apply(&m->match, m->original, m->scratch, weights);
        box.left = (UINT)m->begin;
        box.right = (UINT)m->end;
        box.top = 0;
        box.bottom = 1;
        box.front = 0;
        box.back = 1;
        ID3D11DeviceContext_UpdateSubresource(g_context, (ID3D11Resource *)target, 0, &box, m->scratch, 0, 0);
    }
}

/* Keeps an extra performer's copy of the buffer up to date. Returns 1 if it can be drawn. */
static int update_copy(tracked_buffer *t, int index)
{
    buffer_copy *c = t->copies[index];
    const float *weights = weights_for(index);
    int i;

    if (!c)
    {
        c = (buffer_copy *)calloc(1, sizeof(buffer_copy));
        if (!c)
            return 0;
        t->copies[index] = c;
    }
    if (!c->buffer)
    {
        D3D11_BUFFER_DESC desc = t->desc;
        D3D11_SUBRESOURCE_DATA data;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.CPUAccessFlags = 0;
        data.pSysMem = t->full;
        data.SysMemPitch = 0;
        data.SysMemSlicePitch = 0;
        /* The device's own CreateBuffer (not the hook, which would track the copy as a new face). */
        if (!g_device || FAILED(g_create_buffer(g_device, &desc, t->full ? &data : NULL, &c->buffer)) || !c->buffer)
        {
            c->buffer = NULL;
            return 0;
        }
        if (!t->full)
            ID3D11DeviceContext_CopyResource(g_context, (ID3D11Resource *)c->buffer, (ID3D11Resource *)t->buffer);
        c->ready = 0;
        runtime_log("performer %d gets its own copy of a face buffer (%u KB): several performers wear the same avatar",
                    index, (unsigned)(t->size / 1024));
    }

    {
        int changed = !c->ready;
        for (i = 0; i < t->mesh_count && !changed; i++)
            changed = weights_changed(weights, c->applied[i]);
        if (changed)
        {
            write_ranges(t, c->buffer, weights);
            for (i = 0; i < t->mesh_count; i++)
                memcpy(c->applied[i], weights, sizeof(c->applied[i]));
            c->ready = 1;
        }
    }
    return 1;
}

static void update_buffers(void)
{
    int b, i;
    LONG shared = 0;

    EnterCriticalSection(&g_lock);
    for (b = 0; b < g_buffer_count; b++)
    {
        tracked_buffer *t = &g_buffers[b];
        const vrd_avatar *avatar = t->meshes[0].match.avatar;
        const float *weights;
        int changed = 0;
        ULONG references;

        /* The game released its object: drop ours too. */
        ID3D11Buffer_AddRef(t->buffer);
        references = ID3D11Buffer_Release(t->buffer);
        if (references <= 1)
        {
            ID3D11Buffer_Release(t->buffer);
            free_tracked(t);
            g_buffers[b] = g_buffers[--g_buffer_count];
            b--;
            continue;
        }

        t->primary = primary_performer(avatar);
        weights = weights_for(t->primary);

        /* Extra performers wearing the same avatar draw from their own copies. */
        for (i = 0; i < ROB_CHARA_COUNT; i++)
        {
            t->copy_active[i] = 0;
            if (i == t->primary || g_performers[i].avatar != avatar || !g_performers[i].have_lips)
                continue;
            if (update_copy(t, i))
            {
                t->copy_active[i] = 1;
                shared++;
            }
        }

        for (i = 0; i < t->mesh_count; i++)
            changed |= weights_changed(weights, t->applied[i]);
        if (!changed)
            continue;

        if (t->dynamic)
        {
            /* Whole buffer once (discard), then only the face vertices (no-overwrite): the buffer
             * can hold the whole body, and rewriting all of it every frame is slow. */
            D3D11_MAPPED_SUBRESOURCE mapped;
            int whole = !t->filled;
            if (!whole && FAILED(ID3D11DeviceContext_Map(g_context, (ID3D11Resource *)t->buffer, 0, D3D11_MAP_WRITE_NO_OVERWRITE, 0, &mapped)))
            {
                t->filled = 0; /* not allowed here: rewrite it whole every time */
                whole = 1;
            }
            if (whole && FAILED(ID3D11DeviceContext_Map(g_context, (ID3D11Resource *)t->buffer, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped)))
                continue;
            if (whole)
                memcpy(mapped.pData, t->full, t->size);
            for (i = 0; i < t->mesh_count; i++)
            {
                tracked_mesh *m = &t->meshes[i];
                vrd_apply(&m->match, m->original, (uint8_t *)mapped.pData + m->begin, weights);
            }
            ID3D11DeviceContext_Unmap(g_context, (ID3D11Resource *)t->buffer, 0);
            if (whole && t->updates == 0)
                t->filled = 1;
        }
        else
            write_ranges(t, t->buffer, weights);

        for (i = 0; i < t->mesh_count; i++)
            memcpy(t->applied[i], weights, sizeof(t->applied[i]));
        if (t->updates++ == 0)
        {
            size_t bytes = 0;
            for (i = 0; i < t->mesh_count; i++)
                bytes += t->meshes[i].end - t->meshes[i].begin;
            runtime_log("face shapes applied to a %s vertex buffer of %u KB with %d face mesh(es); %u KB updated per change",
                        t->dynamic ? "dynamic" : "default", (unsigned)(t->size / 1024), t->mesh_count, (unsigned)(bytes / 1024));
        }
    }
    LeaveCriticalSection(&g_lock);
    InterlockedExchange(&g_shared_active, shared);
}

/* ------------------------------------------------------------------ per-performer draws */

/*
 * mdl::draw_sub_mesh (Mega Mix+ 1.03): records one sub-mesh draw. Its second argument is the
 * game's ObjSubMeshArgs: mat_count at 0x20, the skinning matrices at 0x28 and the vertex buffer
 * (p_dx_buffer*, a pointer to the game's dx_buffer) at 0x30.
 */
#define FN_DRAW_SUB_MESH 0x14045BDE0ull
#define ARGS_MAT_COUNT 0x20
#define ARGS_MATS 0x28
#define ARGS_VERTEX_BUFFER 0x30

typedef void(__fastcall *draw_sub_mesh_fn)(void *context, uint8_t *args, void *mat, void *func, int64_t a5, void *cam);
static draw_sub_mesh_fn g_draw_sub_mesh;
static int g_draw_logged[ROB_CHARA_COUNT];

/* Nearest performer wearing the avatar to a point; *margin: how much farther the next one is. */
static int nearest_performer(const vrd_avatar *avatar, const float where[3], float *best_out, float *margin)
{
    float best = 1e30f, second = 1e30f;
    int i, found = -1;
    for (i = 0; i < ROB_CHARA_COUNT; i++)
    {
        float d;
        if (g_performers[i].avatar != avatar || !g_performers[i].have_lips)
            continue;
        d = distance3(where, g_performers[i].lips);
        if (d < best)
        {
            second = best;
            best = d;
            found = i;
        }
        else if (d < second)
            second = d;
    }
    *best_out = best;
    *margin = second - best;
    return found;
}

/*
 * Which performer a face draw belongs to: where the skinning puts the face, against each
 * performer's lips. The skinning matrices may be in world space or relative to the object matrix,
 * so both readings are tried and the closer one is taken.
 */
static int draw_performer(const tracked_buffer *t, const uint8_t *args, const float *object)
{
    const float *mats = *(const float *const *)(args + ARGS_MATS);
    int32_t mat_count = *(const int32_t *)(args + ARGS_MAT_COUNT);
    const vrd_avatar *avatar = t->meshes[0].match.avatar;
    float skinned[3], placed[3], best, margin, best2 = 1e30f, margin2 = 0;
    int who, who2 = -1;

    if (!mats || mat_count <= 0)
        return -1;
    vrd_transform_point(mats, t->meshes[0].match.mesh->anchor, skinned);
    who = nearest_performer(avatar, skinned, &best, &margin);
    if (object)
    {
        vrd_transform_point(object, skinned, placed);
        who2 = nearest_performer(avatar, placed, &best2, &margin2);
    }
    if (who2 >= 0 && best2 < best)
    {
        who = who2;
        best = best2;
        margin = margin2;
    }
    if (who < 0 || best > 0.35f || margin < 0.08f)
        return -1;
    return who;
}

static void __fastcall hook_draw_sub_mesh(void *context, uint8_t *args, void *mat, void *func, int64_t a5, void *cam)
{
    void **field = NULL, *saved = NULL;

    if (g_shared_active && args)
    {
        void *p_dx = *(void **)(args + ARGS_VERTEX_BUFFER);
        uint8_t *dx = p_dx ? *(uint8_t **)p_dx : NULL;
        if (dx)
        {
            ID3D11Buffer *buffer = *(ID3D11Buffer **)(dx + DX_BUFFER_D3D);
            int b;
            /* Never wait in a draw: if the face update holds the lock, this draw keeps the shared face. */
            if (g_closing || !TryEnterCriticalSection(&g_lock))
                goto draw;
            for (b = 0; b < g_buffer_count; b++)
            {
                tracked_buffer *t = &g_buffers[b];
                int who;
                buffer_copy *c;
                if (t->buffer != buffer)
                    continue;
                who = draw_performer(t, args, (const float *)mat);
                if (who >= 0 && who != t->primary && t->copy_active[who] && (c = t->copies[who]) != NULL && c->ready)
                {
                    if (!c->fake_ready)
                    {
                        memcpy(c->fake, dx, DX_BUFFER_SIZE);
                        *(int32_t *)c->fake = 0x3FFFFFFF;          /* never released by the game */
                        *(void **)(c->fake + 0x08) = NULL;          /* not in a free list */
                        *(ID3D11Buffer **)(c->fake + DX_BUFFER_D3D) = c->buffer;
                        c->p_dx = c->fake;
                        c->fake_ready = 1;
                    }
                    field = (void **)(args + ARGS_VERTEX_BUFFER);
                    saved = *field;
                    *field = &c->p_dx;
                    if (!g_draw_logged[who])
                    {
                        g_draw_logged[who] = 1;
                        runtime_log("performer %d's face is drawn from its own copy", who);
                    }
                }
                break;
            }
            LeaveCriticalSection(&g_lock);
        }
    }

draw:
    g_draw_sub_mesh(context, args, mat, func, a5, cam);
    if (field)
        *field = saved;
}

static void install_draw_hook(void)
{
    void *target = (void *)game_address(FN_DRAW_SUB_MESH);
    MEMORY_BASIC_INFORMATION info;
    char why[160];

    if (!VirtualQuery(target, &info, sizeof(info)) ||
        !(info.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)))
    {
        runtime_log("per-performer faces off: the draw function is not where this game version has it");
        return;
    }
    if (vrd_hook_install(target, (void *)hook_draw_sub_mesh, (void **)&g_draw_sub_mesh, why, sizeof(why)) != 0)
    {
        g_draw_sub_mesh = NULL;
        runtime_log("per-performer faces off (%s): performers wearing the same avatar share one face", why);
        return;
    }
    runtime_log("per-performer faces ready (draw hook installed)");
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
typedef BOOLEAN(NTAPI *dll_shutdown_fn)(void);
static dll_shutdown_fn g_dll_shutdown; /* ntdll RtlDllShutdownInProgress: the process is exiting */

static LONG CALLBACK crash_handler(EXCEPTION_POINTERS *exception)
{
    static volatile LONG reported;
    DWORD code = exception->ExceptionRecord->ExceptionCode;
    char where[512], line[2048];
    size_t used;
    int i, found;

    /*
     * This runs for every exception, also the ones the game raises and handles itself, and
     * also while the game closes. It must never wait for a lock: a lock held by a thread that
     * Windows has already ended at exit is never released, and waiting for it froze the game
     * (full screen, unclosable). So: nothing while closing, no C++ exceptions (the game throws
     * and catches those itself), and only lock-free writes.
     */
    if (g_closing || (g_dll_shutdown && g_dll_shutdown()))
        return EXCEPTION_CONTINUE_SEARCH;
    if (code != EXCEPTION_ACCESS_VIOLATION && code != EXCEPTION_ILLEGAL_INSTRUCTION && code != EXCEPTION_PRIV_INSTRUCTION &&
        code != EXCEPTION_INT_DIVIDE_BY_ZERO && code != EXCEPTION_STACK_OVERFLOW && code != EXCEPTION_ARRAY_BOUNDS_EXCEEDED &&
        code != 0xC0000409 /* stack buffer overrun / fail fast */ && code != 0xC0000374 /* heap corruption */)
        return EXCEPTION_CONTINUE_SEARCH;
    if (InterlockedIncrement(&reported) > 4)
        return EXCEPTION_CONTINUE_SEARCH;

    describe_address((uintptr_t)exception->ExceptionRecord->ExceptionAddress, where, sizeof(where));
    if (code == EXCEPTION_ACCESS_VIOLATION && exception->ExceptionRecord->NumberParameters >= 2)
        safe_log("EXCEPTION 0x%08lx at %s (%s address 0x%llx)", code, where,
                    exception->ExceptionRecord->ExceptionInformation[0] == 0 ? "reading" :
                    exception->ExceptionRecord->ExceptionInformation[0] == 1 ? "writing" : "executing",
                    (unsigned long long)exception->ExceptionRecord->ExceptionInformation[1]);
    else
        safe_log("EXCEPTION 0x%08lx at %s", code, where);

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
        safe_log("%s", line);
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

/* ------------------------------------------------------------------ random textures */

/*
 * texswap\<set>.vdt (written by the converter): the avatar's textures that have other pictures,
 * each with the FNV-1a hash of its data and the other pictures encoded exactly like it (same
 * size, format and mips). When the game creates a texture whose data has that hash (it does each
 * time it loads the avatar), a picture is picked at random: the texture's own or one of the
 * others, whose data is then created in its place.
 */
typedef struct swap_texture
{
    uint64_t hash;
    uint32_t format; /* 1: BC1, 3: BC3 */
    uint32_t width, height, mips, count, bytes;
    char key[256];
    char **names;    /* count + 1: the texture's own picture is "the first" */
    int file;        /* index into g_swap_files */
    long long offset; /* of the first other picture */
    int hits;         /* times recognised */
} swap_texture;

typedef HRESULT(STDMETHODCALLTYPE *create_texture2d_fn)(ID3D11Device *, const D3D11_TEXTURE2D_DESC *,
                                                        const D3D11_SUBRESOURCE_DATA *, ID3D11Texture2D **);
static create_texture2d_fn g_create_texture2d;
static swap_texture *g_swaps;
static int g_swap_count;
static wchar_t (*g_swap_files)[MAX_PATH * 2];
static int g_swap_file_count;
static uint64_t g_random_state;
static int g_swap_misses;

static int next_random(int below)
{
    g_random_state ^= g_random_state << 13;
    g_random_state ^= g_random_state >> 7;
    g_random_state ^= g_random_state << 17;
    return (int)(g_random_state % (uint64_t)below);
}

static int read_name(FILE *file, char *out, size_t capacity)
{
    uint16_t length;
    if (fread(&length, 2, 1, file) != 1 || length >= capacity || (length && fread(out, 1, length, file) != length))
        return 0;
    out[length] = 0;
    return 1;
}

static void load_one_swap_file(const wchar_t *path, const wchar_t *shown)
{
    FILE *file = _wfopen(path, L"rb");
    char magic[4];
    uint32_t version, count, e;
    int index;

    if (!file)
        return;
    if (fread(magic, 1, 4, file) != 4 || memcmp(magic, "VDTX", 4) != 0 || fread(&version, 4, 1, file) != 1 || version != 1 ||
        fread(&count, 4, 1, file) != 1 || count > 4096)
    {
        runtime_log("random textures: %ls is not a texture file this build reads", shown);
        fclose(file);
        return;
    }
    {
        void *grown = realloc(g_swap_files, (g_swap_file_count + 1) * sizeof(*g_swap_files));
        if (!grown)
        {
            fclose(file);
            return;
        }
        g_swap_files = grown;
        wcsncpy(g_swap_files[g_swap_file_count], path, MAX_PATH * 2 - 1);
        g_swap_files[g_swap_file_count][MAX_PATH * 2 - 1] = 0;
        index = g_swap_file_count++;
    }
    for (e = 0; e < count; e++)
    {
        swap_texture t;
        uint32_t k;
        void *grown;
        memset(&t, 0, sizeof(t));
        if (fread(&t.hash, 8, 1, file) != 1 || fread(&t.format, 4, 1, file) != 1 || fread(&t.width, 4, 1, file) != 1 ||
            fread(&t.height, 4, 1, file) != 1 || fread(&t.mips, 4, 1, file) != 1 || fread(&t.count, 4, 1, file) != 1 ||
            fread(&t.bytes, 4, 1, file) != 1 || !read_name(file, t.key, sizeof(t.key)) || t.count == 0 || t.count > 1000 ||
            !(t.names = (char **)calloc(t.count + 1, sizeof(char *))))
            break;
        for (k = 1; k <= t.count; k++)
        {
            char name[256];
            if (!read_name(file, name, sizeof(name)))
                break;
            t.names[k] = _strdup(name);
        }
        t.names[0] = _strdup("its own picture");
        t.file = index;
        t.offset = _ftelli64(file);
        _fseeki64(file, (long long)t.bytes * t.count, SEEK_CUR);
        if (!(grown = realloc(g_swaps, (g_swap_count + 1) * sizeof(swap_texture))))
            break;
        g_swaps = grown;
        g_swaps[g_swap_count++] = t;
        runtime_log("random textures: %ls: texture %s (%ux%u %s, %u mips) has %u other picture(s); recognised by %016llx",
                    shown, t.key, t.width, t.height, t.format == 3 ? "DXT5" : "DXT1", t.mips, t.count,
                    (unsigned long long)t.hash);
    }
    fclose(file);
}

static void load_swaps(void)
{
    wchar_t search[MAX_PATH * 2], path[MAX_PATH * 2];
    WIN32_FIND_DATAW data;
    HANDLE find;
    LARGE_INTEGER counter;

    QueryPerformanceCounter(&counter);
    g_random_state = (uint64_t)counter.QuadPart ^ ((uint64_t)GetCurrentProcessId() << 32) ^ 0x9E3779B97F4A7C15ull;
    if (!g_random_state)
        g_random_state = 1;

    _snwprintf(search, MAX_PATH * 2, L"%s\\texswap\\*.vdt", g_mod_dir);
    find = FindFirstFileW(search, &data);
    if (find == INVALID_HANDLE_VALUE)
        return;
    do
    {
        _snwprintf(path, MAX_PATH * 2, L"%s\\texswap\\%s", g_mod_dir, data.cFileName);
        load_one_swap_file(path, data.cFileName);
    } while (FindNextFileW(find, &data));
    FindClose(find);
}

/* FNV-1a over every mip as the game hands it over (rows of 4x4 blocks, each mip's own pitch). */
static uint64_t texture_hash(const D3D11_TEXTURE2D_DESC *desc, const D3D11_SUBRESOURCE_DATA *initial, uint32_t block)
{
    uint64_t hash = 14695981039346656037ull;
    uint32_t m;
    for (m = 0; m < desc->MipLevels; m++)
    {
        uint32_t w = desc->Width >> m ? desc->Width >> m : 1, h = desc->Height >> m ? desc->Height >> m : 1;
        uint32_t row = (w + 3) / 4 * block, rows = (h + 3) / 4, r, b;
        const uint8_t *data = (const uint8_t *)initial[m].pSysMem;
        if (!data)
            return 0;
        for (r = 0; r < rows; r++)
        {
            const uint8_t *line = data + (size_t)r * (initial[m].SysMemPitch ? initial[m].SysMemPitch : row);
            for (b = 0; b < row; b++)
            {
                hash ^= line[b];
                hash *= 1099511628211ull;
            }
        }
    }
    return hash;
}

static HRESULT STDMETHODCALLTYPE hook_create_texture2d(ID3D11Device *device, const D3D11_TEXTURE2D_DESC *desc,
                                                       const D3D11_SUBRESOURCE_DATA *initial, ID3D11Texture2D **texture)
{
    uint32_t format, block;
    uint64_t hash = 0;
    int i, alike = -1;

    if (g_closing || !g_swap_count || !desc || desc->ArraySize != 1 || desc->MipLevels == 0 || desc->MipLevels > 16)
        return g_create_texture2d(device, desc, initial, texture);
    format = desc->Format == DXGI_FORMAT_BC1_UNORM || desc->Format == DXGI_FORMAT_BC1_UNORM_SRGB   ? 1
             : desc->Format == DXGI_FORMAT_BC3_UNORM || desc->Format == DXGI_FORMAT_BC3_UNORM_SRGB ? 3
                                                                                                   : 0;
    if (!format)
        return g_create_texture2d(device, desc, initial, texture);
    block = format == 1 ? 8 : 16;

    for (i = 0; i < g_swap_count; i++)
    {
        swap_texture *t = &g_swaps[i];
        if (t->format != format || t->width != desc->Width || t->height != desc->Height || t->mips != desc->MipLevels)
            continue;
        if (alike < 0 && !t->hits)
            alike = i; /* a texture of that size not recognised yet: worth a note if nothing matches */
        if (!initial)
            break;
        if (!hash && !(hash = texture_hash(desc, initial, block)))
            break;
        if (hash != t->hash)
            continue;
        t->hits++;

        {
            int pick = next_random((int)t->count + 1);
            D3D11_SUBRESOURCE_DATA other[16];
            uint8_t *data;
            FILE *file;
            HRESULT result;
            uint32_t m;
            size_t at = 0;

            runtime_log("random textures: texture %s loads with %s (%d of %u)", t->key, t->names[pick] ? t->names[pick] : "?",
                        pick + 1, t->count + 1);
            if (pick == 0)
                return g_create_texture2d(device, desc, initial, texture);
            data = (uint8_t *)malloc(t->bytes);
            file = data ? _wfopen(g_swap_files[t->file], L"rb") : NULL;
            if (!file || _fseeki64(file, t->offset + (long long)t->bytes * (pick - 1), SEEK_SET) != 0 ||
                fread(data, 1, t->bytes, file) != t->bytes)
            {
                runtime_log("random textures: the picture could not be read from the texture file; its own is shown");
                if (file)
                    fclose(file);
                free(data);
                return g_create_texture2d(device, desc, initial, texture);
            }
            fclose(file);
            for (m = 0; m < desc->MipLevels; m++)
            {
                uint32_t w = desc->Width >> m ? desc->Width >> m : 1, h = desc->Height >> m ? desc->Height >> m : 1;
                uint32_t row = (w + 3) / 4 * block;
                other[m].pSysMem = data + at;
                other[m].SysMemPitch = row;
                other[m].SysMemSlicePitch = 0;
                at += (size_t)row * ((h + 3) / 4);
            }
            result = at == t->bytes ? g_create_texture2d(device, desc, other, texture) : E_FAIL;
            free(data);
            if (SUCCEEDED(result))
                return result;
            runtime_log("random textures: the picture could not be created (0x%08lx); its own is shown", (unsigned long)result);
            return g_create_texture2d(device, desc, initial, texture);
        }
    }

    if (alike >= 0 && g_swap_misses < 12)
    {
        g_swap_misses++;
        if (!initial)
            runtime_log("random textures: a %ux%u texture like %s was created without data (it is filled later): not swapped",
                        desc->Width, desc->Height, g_swaps[alike].key);
        else
            runtime_log("random textures: a %ux%u texture like %s was created, but its data (%016llx) is not that texture's",
                        desc->Width, desc->Height, g_swaps[alike].key, (unsigned long long)hash);
    }
    return g_create_texture2d(device, desc, initial, texture);
}

__declspec(dllexport) void D3DInit(IDXGISwapChain *swap_chain, ID3D11Device *device, ID3D11DeviceContext *context)
{
    void **vtable;
    DWORD protect;
    (void)swap_chain;

    if (!device || !context)
        return;

    /* ID3D11Device::CreateTexture2D is the sixth vtable entry: random textures. */
    vtable = *(void ***)device;
    if (g_swap_count && !g_create_texture2d && VirtualProtect(&vtable[5], sizeof(void *), PAGE_EXECUTE_READWRITE, &protect))
    {
        g_create_texture2d = (create_texture2d_fn)vtable[5];
        vtable[5] = (void *)hook_create_texture2d;
        VirtualProtect(&vtable[5], sizeof(void *), protect, &protect);
        runtime_log("random textures ready for %d texture(s)", g_swap_count);
    }

    if (g_avatar_count == 0 || g_create_buffer)
        return;

    g_context = context;
    ID3D11DeviceContext_AddRef(context);
    g_device = device;
    ID3D11Device_AddRef(device);

    /* ID3D11Device::CreateBuffer is the fourth vtable entry (after IUnknown). */
    if (!VirtualProtect(&vtable[3], sizeof(void *), PAGE_EXECUTE_READWRITE, &protect))
        return;
    g_create_buffer = (create_buffer_fn)vtable[3];
    vtable[3] = (void *)hook_create_buffer;
    VirtualProtect(&vtable[3], sizeof(void *), protect, &protect);

    runtime_log("faces ready for %d avatar(s)", g_avatar_count);
    if (check_game())
        install_draw_hook();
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

    if (g_closing || g_avatar_count == 0 || !g_context || !check_game())
        return;

    QueryPerformanceCounter(&now);
    if (!frequency.QuadPart)
        QueryPerformanceFrequency(&frequency);
    dt = last.QuadPart ? (float)((double)(now.QuadPart - last.QuadPart) / (double)frequency.QuadPart) : 0.016f;
    last = now;

    {
        static double work_total, work_max, frame_total, frame_max;
        static int timed, reports;
        LARGE_INTEGER done;
        double work;

        update_bodies();
        update_faces(dt);
        if (g_buffer_count > 0)
            update_buffers();

        /* The first minutes: frame time and this DLL's share of it, every 10 seconds. */
        QueryPerformanceCounter(&done);
        work = (double)(done.QuadPart - now.QuadPart) * 1000.0 / (double)frequency.QuadPart;
        if (reports < 12)
        {
            work_total += work;
            if (work > work_max)
                work_max = work;
            frame_total += dt * 1000.0;
            if (dt * 1000.0 > frame_max)
                frame_max = dt * 1000.0;
            if (++timed == 600)
            {
                runtime_log("last 600 frames: %.1f ms per frame on average (slowest %.1f ms); VRoidDiva.dll used %.3f ms per frame (most %.3f ms)",
                            frame_total / timed, frame_max, work_total / timed, work_max);
                reports++;
                timed = 0;
                work_total = work_max = frame_total = frame_max = 0;
            }
        }
    }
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
    load_swaps();
    runtime_log("Init done (build %s): %d avatar(s) with face data", VRD_BUILD_ID, g_avatar_count);
    open_safe_log();
    {
        HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        if (ntdll)
            g_dll_shutdown = (dll_shutdown_fn)(void *)GetProcAddress(ntdll, "RtlDllShutdownInProgress");
    }
    AddVectoredExceptionHandler(0, crash_handler);
}
