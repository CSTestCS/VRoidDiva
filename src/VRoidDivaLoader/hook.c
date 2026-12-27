#include "hook.h"

#include <string.h>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <stdio.h>
#include <windows.h>
#endif

/* ModRM (+SIB, displacement) length; 0 for RIP-relative addressing. */
static size_t modrm_length(const uint8_t *p)
{
    uint8_t modrm = p[0], mod = modrm >> 6, rm = modrm & 7;
    size_t length = 1;
    if (mod == 3)
        return 1;
    if (rm == 4)
    {
        uint8_t sib = p[1];
        length++;
        if (mod == 0 && (sib & 7) == 5)
            length += 4;
    }
    else if (mod == 0 && rm == 5)
        return 0; /* RIP-relative: would point elsewhere once moved */
    if (mod == 1)
        length += 1;
    else if (mod == 2)
        length += 4;
    return length;
}

size_t vrd_insn_length(const uint8_t *code)
{
    const uint8_t *p = code;
    int rex_w = 0, operand16 = 0;
    size_t m;

    /* one legacy prefix at most */
    if (*p == 0x66)
    {
        operand16 = 1;
        p++;
    }
    else if (*p == 0xF2 || *p == 0xF3)
        p++;
    if ((*p & 0xF0) == 0x40)
    {
        rex_w = (*p & 0x08) != 0;
        p++;
    }

    switch (*p)
    {
    case 0x50: case 0x51: case 0x52: case 0x53: case 0x54: case 0x55: case 0x56: case 0x57: /* push */
    case 0x58: case 0x59: case 0x5A: case 0x5B: case 0x5C: case 0x5D: case 0x5E: case 0x5F: /* pop */
    case 0x90: /* nop */
        return (size_t)(p - code) + 1;

    case 0x01: case 0x03: case 0x09: case 0x0B: case 0x21: case 0x23: case 0x29: case 0x2B: /* add/or/and/sub */
    case 0x31: case 0x33: case 0x39: case 0x3B: case 0x85: /* xor/cmp/test */
    case 0x88: case 0x89: case 0x8A: case 0x8B: case 0x8D: /* mov, lea */
        m = modrm_length(p + 1);
        return m ? (size_t)(p - code) + 1 + m : 0;

    case 0x83: case 0xC6: /* alu r/m, imm8; mov r/m8, imm8 */
        m = modrm_length(p + 1);
        return m ? (size_t)(p - code) + 1 + m + 1 : 0;

    case 0x81: case 0xC7: /* alu r/m, imm32; mov r/m, imm32 */
        m = modrm_length(p + 1);
        return m ? (size_t)(p - code) + 1 + m + (operand16 ? 2 : 4) : 0;

    case 0xB8: case 0xB9: case 0xBA: case 0xBB: case 0xBC: case 0xBD: case 0xBE: case 0xBF: /* mov r, imm */
        return (size_t)(p - code) + 1 + (rex_w ? 8 : operand16 ? 2 : 4);

    case 0x6A: /* push imm8 */
        return (size_t)(p - code) + 2;
    case 0x68: /* push imm32 */
        return (size_t)(p - code) + 5;

    case 0x0F:
        switch (p[1])
        {
        case 0x10: case 0x11: case 0x28: case 0x29: case 0x57: case 0x1F: /* movups/movss/movaps, xorps, nop r/m */
        case 0xB6: case 0xB7: case 0xBE: case 0xBF: /* movzx, movsx */
            m = modrm_length(p + 2);
            return m ? (size_t)(p - code) + 2 + m : 0;
        }
        return 0;
    }
    return 0;
}

size_t vrd_hook_prologue(const uint8_t *code, uint64_t address, uint64_t *jump_target)
{
    size_t total = 0;
    *jump_target = 0;

    /* Another hook got here first: follow its jump. */
    if (code[0] == 0xE9)
    {
        int32_t rel;
        memcpy(&rel, code + 1, 4);
        *jump_target = address + 5 + (int64_t)rel;
        return 5;
    }
    if (code[0] == 0xFF && code[1] == 0x25)
    {
        int32_t rel;
        memcpy(&rel, code + 2, 4);
        if (rel == 0)
        {
            memcpy(jump_target, code + 6, 8);
            return 14;
        }
        return 0; /* the address is stored elsewhere: not followed */
    }

    while (total < 5)
    {
        size_t length = vrd_insn_length(code + total);
        if (length == 0)
            return 0;
        total += length;
    }
    return total;
}

#ifdef _WIN32
static void write_absolute_jump(uint8_t *at, uint64_t destination)
{
    at[0] = 0xFF;
    at[1] = 0x25;
    memset(at + 2, 0, 4);
    memcpy(at + 6, &destination, 8);
}

/* Memory within 2 GB of the target, for the 5-byte jump to reach. */
static uint8_t *allocate_near(uint64_t target)
{
    SYSTEM_INFO info;
    uint64_t granularity, start, address;
    GetSystemInfo(&info);
    granularity = info.dwAllocationGranularity;
    start = target > 0x70000000ull ? target - 0x70000000ull : granularity;
    start -= start % granularity;
    for (address = start; address < target + 0x70000000ull; address += granularity)
    {
        void *p = VirtualAlloc((void *)address, 4096, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE);
        if (p)
            return (uint8_t *)p;
    }
    return NULL;
}

int vrd_hook_install(void *target, void *detour, void **original, char *why, size_t why_size)
{
    uint8_t *code = (uint8_t *)target, *page, *trampoline;
    uint64_t jump_target = 0;
    size_t length;
    int64_t rel;
    DWORD protect;

    length = vrd_hook_prologue(code, (uint64_t)(uintptr_t)code, &jump_target);
    if (length == 0)
    {
        _snprintf(why, why_size, "unknown code %02X %02X %02X %02X %02X %02X %02X %02X %02X %02X %02X %02X",
                  code[0], code[1], code[2], code[3], code[4], code[5], code[6], code[7], code[8], code[9], code[10], code[11]);
        why[why_size - 1] = 0;
        return -1;
    }

    page = allocate_near((uint64_t)(uintptr_t)code);
    if (!page)
    {
        _snprintf(why, why_size, "no memory near the game code");
        why[why_size - 1] = 0;
        return -1;
    }

    /* page: [jump to detour][trampoline: moved instructions, jump back] */
    write_absolute_jump(page, (uint64_t)(uintptr_t)detour);
    trampoline = page + 32;
    if (jump_target)
        write_absolute_jump(trampoline, jump_target);
    else
    {
        memcpy(trampoline, code, length);
        write_absolute_jump(trampoline + length, (uint64_t)(uintptr_t)code + length);
    }
    FlushInstructionCache(GetCurrentProcess(), page, 4096);

    rel = (int64_t)(uintptr_t)page - ((int64_t)(uintptr_t)code + 5);
    if (rel > 0x7FFFFFFF || rel < -0x7FFFFFFFll)
    {
        VirtualFree(page, 0, MEM_RELEASE);
        _snprintf(why, why_size, "the hook memory is too far from the game code");
        why[why_size - 1] = 0;
        return -1;
    }

    *original = trampoline;
    if (!VirtualProtect(code, length, PAGE_EXECUTE_READWRITE, &protect))
    {
        VirtualFree(page, 0, MEM_RELEASE);
        _snprintf(why, why_size, "the game code could not be changed");
        why[why_size - 1] = 0;
        return -1;
    }
    {
        uint8_t patch[16];
        int32_t rel32 = (int32_t)rel;
        size_t i;
        patch[0] = 0xE9;
        memcpy(patch + 1, &rel32, 4);
        for (i = 5; i < length; i++)
            patch[i] = 0x90;
        memcpy(code, patch, length);
    }
    VirtualProtect(code, length, protect, &protect);
    FlushInstructionCache(GetCurrentProcess(), code, length);
    return 0;
}
#endif
