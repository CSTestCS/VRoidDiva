/*
 * VRoidDiva runtime blend shapes: platform-independent part (file reading, vertex buffer
 * matching, mouth analysis and morphing). The Direct3D and game glue lives in loader.c.
 */
#ifndef VRD_MORPH_H
#define VRD_MORPH_H

#include <stddef.h>
#include <stdint.h>

#define VRD_VISEMES 5 /* A, I, U, E, O */

typedef struct vrd_mesh
{
    uint32_t vertex_count;
    float *positions;     /* vertex_count * 3, exactly as written in the object file */
    uint32_t morph_count;
    uint32_t *vertices;   /* morph_count vertex indices */
    float *deltas[VRD_VISEMES]; /* morph_count * 3 each */
    uint32_t min_vertex, max_vertex;
} vrd_mesh;

typedef struct vrd_mouth
{
    int initialized;
    float gap_min;    /* lip gap with the mouth closed */
    float width_ref;  /* lip corner distance with the mouth relaxed */
    float open_max;   /* largest opening seen, for normalisation */
} vrd_mouth;

/*
 * A helper bone the game does not compute (Mega Mix+ ignores constraint blocks): its world matrix
 * takes the stock source bone's rotation and sits at the bone's own offset from its parent,
 * which keeps the avatar's proportions while following the stock animation.
 */
typedef struct vrd_bone
{
    uint32_t index;   /* entry in the object's EX matrix table */
    uint32_t parent;  /* entry of the parent (computed earlier, or filled by the game) */
    uint32_t source;  /* entry of the stock bone whose rotation is copied */
    float local[3];   /* position in the parent's frame */
} vrd_bone;

typedef struct vrd_avatar
{
    int32_t item_number;
    int32_t chara_index;
    float rest_gap, rest_width;
    uint32_t object_set_id; /* version 2+ */
    uint32_t mesh_count;
    vrd_mesh *meshes;

    /* version 3+: runtime retargeting */
    uint32_t body_object_id;
    uint32_t table_count;  /* expected size of the EX matrix table */
    uint32_t bone_count;
    vrd_bone *bones;

    /* runtime state */
    vrd_mouth mouth;
    float target[VRD_VISEMES];
    float weights[VRD_VISEMES];
    float applied[VRD_VISEMES];
    int on_stage;
} vrd_avatar;

/* A vertex buffer recognised as one of our meshes. */
typedef struct vrd_match
{
    vrd_avatar *avatar;
    vrd_mesh *mesh;
    size_t first;  /* byte offset of vertex 0's position */
    size_t stride; /* bytes between vertices */
} vrd_match;

/* Every mesh of every avatar found in a buffer (a buffer can hold several meshes). Returns the count. */
int vrd_find_all(vrd_avatar *avatars, int avatar_count, const void *data, size_t size, vrd_match *matches, int max);

/* Reads a .vdm file written by the converter. Returns 0 on success. */
int vrd_load(const void *data, size_t size, vrd_avatar *avatar);
void vrd_free(vrd_avatar *avatar);

/* Looks for any of the avatars' meshes in a vertex buffer's initial data. */
int vrd_find(vrd_avatar *avatars, int avatar_count, const void *data, size_t size, vrd_match *match);

/* Byte range of the buffer that morphing rewrites. */
void vrd_range(const vrd_match *match, size_t *begin, size_t *end);

/*
 * Writes the morphed vertices into out, which holds a copy of the original bytes
 * [begin, end) of the buffer (from vrd_range), using the given viseme weights.
 */
void vrd_apply(const vrd_match *match, const void *original, void *out, const float weights[VRD_VISEMES]);

/*
 * Turns the game's lip bones into target viseme weights.
 * gap: distance between the upper and lower lip bones; width: between the mouth corners.
 */
void vrd_mouth_update(vrd_avatar *avatar, float gap, float width, float out[VRD_VISEMES]);

/*
 * Computes the avatar's retargeted bones in an EX matrix table (count matrices of 16 floats,
 * rows with the translation in the fourth column). Returns the number of bones written, or -1
 * if the table does not have the size the converter expected.
 */
int vrd_retarget(const vrd_avatar *avatar, float *table, uint32_t count);

/* Moves the current weights toward the targets (dt in seconds). */
void vrd_smooth(float weights[VRD_VISEMES], const float target[VRD_VISEMES], float dt);

#endif
