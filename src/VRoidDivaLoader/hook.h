/*
 * A small x64 function hook: the first instructions of the target are moved to a trampoline and
 * replaced by a jump to the detour. Only instructions this decoder fully understands are moved
 * (no RIP-relative operands, no relative branches except a jump left by another hook); anything
 * else refuses the hook instead of guessing.
 */
#ifndef VRD_HOOK_H
#define VRD_HOOK_H

#include <stddef.h>
#include <stdint.h>

/* Length of the instruction at code, or 0 if it is not one the hook may move. */
size_t vrd_insn_length(const uint8_t *code);

/*
 * How many bytes from code are moved for a 5-byte jump (whole instructions), or 0 if refused.
 * *jump_target is set (non-zero) when the first instruction is an existing jump (E9 rel32 or
 * FF 25 absolute), which is then followed instead of copied.
 */
size_t vrd_hook_prologue(const uint8_t *code, uint64_t address, uint64_t *jump_target);

#ifdef _WIN32
/* Installs the hook; *original receives a callable trampoline. Returns 0 on success. */
int vrd_hook_install(void *target, void *detour, void **original, char *why, size_t why_size);
#endif

#endif
