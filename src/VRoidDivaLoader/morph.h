/*
 * VRoidDiva runtime blend shapes: platform-independent part (file reading, vertex buffer
 * matching, face analysis and morphing). The Direct3D and game glue lives in loader.c.
 */
#ifndef VRD_MORPH_H
#define VRD_MORPH_H

/* A wink: one eye at least this closed, and this much more closed than the other. */
#define VRD_WINK_CLOSED 0.9f
#define VRD_WINK_GAP 0.5f


#include <stddef.h>
#include <stdint.h>

#define VRD_VISEMES 5 /* A, I, U, E, O */

/* Every shape the converter can write, in file order. */
enum
{
    VRD_A, VRD_I, VRD_U, VRD_E, VRD_O,
    VRD_BLINK, VRD_BLINK_L, VRD_BLINK_R,
    VRD_HAPPY, VRD_ANGRY, VRD_SAD, VRD_RELAXED, VRD_SURPRISED,
    VRD_LOOK_UP, VRD_LOOK_DOWN, VRD_LOOK_LEFT, VRD_LOOK_RIGHT,
    VRD_SHAPES
};

#define VRD_FACE_BONES_MAX 32

/*
 * Per performer face state handed to vrd_apply: the shape weights, then for each eye (left,
 * right) its rotation in object space minus the identity (9 floats each; zeros = not turned).
 */
#define VRD_STATE (VRD_SHAPES + 18)
#define VRD_STATE_EYE(side) (VRD_SHAPES + 9 * (side))

/* Game bone indices (mot_bone_index, Mega Mix+) the face reading uses. */
#define VRD_BONE_HEAD 0x0D /* j_kao_wj */
#define VRD_BONE_EYE_L 0x15
#define VRD_BONE_EYE_R 0x19
#define VRD_BONE_EYELID_L_A 0x1D
#define VRD_BONE_EYELID_L_B 0x1F
#define VRD_BONE_EYELID_R_A 0x21
#define VRD_BONE_EYELID_R_B 0x23
#define VRD_BONE_MABU_L_D 0x3F
#define VRD_BONE_MABU_L_U 0x45
#define VRD_BONE_MABU_R_D 0x4D
#define VRD_BONE_MABU_R_U 0x53
#define VRD_BONE_MAYU_L 0x59
#define VRD_BONE_MAYU_R 0x5F
#define VRD_BONE_KUTI_L 0x2F
#define VRD_BONE_KUTI_R 0x35
#define VRD_BONE_KUTI_U 0x37
#define VRD_BONE_KUTI_D 0x25

typedef struct vrd_mesh
{
    uint32_t vertex_count;
    float *positions;     /* vertex_count * 3, exactly as written in the object file */
    uint32_t morph_count;
    uint32_t *vertices;   /* morph_count vertex indices */
    float *deltas[VRD_SHAPES]; /* morph_count * 3 each; NULL when the avatar lacks the shape */
    uint32_t min_vertex, max_vertex;
    float anchor[3];      /* centre of the morphed vertices (bind space) */
    /* version 5+: morphed vertices that turn with an eye */
    uint32_t eye_count;
    uint32_t *eye_slots;  /* index into vertices[] */
    uint32_t *eye_sides;  /* 0 left, 1 right */
    float *eye_weights;
} vrd_mesh;

typedef struct vrd_mouth
{
    int initialized;
    float gap_min;    /* lip gap with the mouth closed */
    float width_ref;  /* lip corner distance with the mouth relaxed */
    float open_max;   /* largest opening seen, for normalisation */
} vrd_mouth;

/* A stock face bone at rest, in the head bone's frame (row vectors: three axis rows, position row). */
typedef struct vrd_face_bone
{
    uint32_t index;
    float rest[12];
} vrd_face_bone;

typedef struct vrd_avatar
{
    int32_t item_number;
    int32_t chara_index;
    float rest_gap, rest_width;
    uint32_t object_set_id; /* version 2+ */
    uint32_t mesh_count;
    vrd_mesh *meshes;
    uint32_t shape_mask;    /* shapes any mesh has */

    /* version 4+: the stock face at rest and the head's directions (in its own frame) */
    uint32_t face_bone_count;
    vrd_face_bone face_bones[VRD_FACE_BONES_MAX];
    float up[3], forward[3], left[3];

    /* version 5+: the game head bone's rotation at rest in object space (rows) and the eye centres */
    float head_rot[9];
    float eye_center[2][3];
    int has_eyes;

    /* version 3+ */
    uint32_t body_object_id;
    uint32_t table_count;
} vrd_avatar;

/* Game face bones the runtime reads every frame (index into vrd_pose). */
enum
{
    VRD_P_EYE_L, VRD_P_EYE_R,
    VRD_P_LID_LA, VRD_P_LID_LB, VRD_P_LID_RA, VRD_P_LID_RB,
    VRD_P_RIM_LD, VRD_P_RIM_LU, VRD_P_RIM_RD, VRD_P_RIM_RU,
    VRD_P_LASH_L, VRD_P_LASH_R,
    VRD_P_BROW_L, VRD_P_BROW_R,
    VRD_P_KUTI_L, VRD_P_KUTI_R, VRD_P_KUTI_U, VRD_P_KUTI_D,
    VRD_POSE_BONES
};

/* mot_bone_index of each pose slot. */
extern const uint32_t vrd_pose_bone_index[VRD_POSE_BONES];

/* Signal slots in vrd_face.range / signal / base. */
enum
{
    VRD_SIG_LID_ANGLE_L, VRD_SIG_LID_ANGLE_R, VRD_SIG_LASH_L, VRD_SIG_LASH_R,
    VRD_SIG_RIM_L, VRD_SIG_RIM_R, VRD_SIG_SMILE, VRD_SIG_FROWN, VRD_SIG_BROW_UP, VRD_SIG_BROW_DOWN,
    VRD_SIG_YAW, VRD_SIG_PITCH, VRD_SIG_GAP, VRD_SIG_WIDTH, VRD_SIG_COUNT
};

/* Raw measurements whose neutral value is learned while the performer is on stage. */
enum
{
    VRD_B_LASH_L, VRD_B_LASH_R, VRD_B_RIM_L, VRD_B_RIM_R, VRD_B_CORNERS, VRD_B_BROWS, VRD_B_COUNT
};

/* Per performer: what the game's face does, as the avatar's shape weights and eye turns. */
typedef struct vrd_face
{
    vrd_mouth mouth;
    int initialized;
    float time;                 /* seconds on stage */
    float up[3];                /* world up in the head's frame this frame */
    float target[VRD_STATE];
    float weights[VRD_STATE];   /* the state vrd_apply takes */
    float range[VRD_SIG_COUNT]; /* largest movement seen per signal (starts at a floor) */
    float signal[VRD_SIG_COUNT];/* the last signals, for the log */
    float base[VRD_B_COUNT];    /* learned neutral values */
    int has_base[VRD_B_COUNT];
    float lid_base[4][9];       /* learned neutral eyelid rotations (head frame) */
    int has_lid_base[4];
    float eye_base[2][9];       /* learned neutral eye rotations (head frame) */
    int has_eye_base[2];
} vrd_face;

/*
 * One performer's face this frame: the head bone and the bones of vrd_pose_bone_index as 4x4
 * matrices in either row- or column-vector layout; have[i] is 0 when the game did not give one.
 */
typedef struct vrd_pose
{
    int have_head;
    float head[16];
    int have[VRD_POSE_BONES];
    float bones[VRD_POSE_BONES][16];
} vrd_pose;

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
 * [begin, end) of the buffer (from vrd_range), using a face state (shape weights, eye turns).
 */
void vrd_apply(const vrd_match *match, const void *original, void *out, const float state[VRD_STATE]);

/*
 * Turns the game's lip bones into target viseme weights (out[0..4]).
 * gap: distance between the upper and lower lip bones; width: between the mouth corners.
 */
void vrd_mouth_update(vrd_mouth *mouth, const vrd_avatar *avatar, float gap, float width, float out[VRD_VISEMES]);

/* The whole face: mouth, blinking, gaze and expressions from the game's face bones. */
void vrd_face_update(vrd_face *face, const vrd_avatar *avatar, const vrd_pose *pose, float dt);

/* Relaxes a face that is off stage (for the next song). */
void vrd_face_reset(vrd_face *face);

/* Index of a game bone in avatar->face_bones, or -1. */
int vrd_face_bone_slot(const vrd_avatar *avatar, uint32_t index);

/* Transforms a point by a 4x4 matrix in either layout. */
void vrd_transform_point(const float m[16], const float p[3], float out[3]);

/* Moves the current state toward the target (dt in seconds). */
void vrd_smooth(float weights[VRD_STATE], const float target[VRD_STATE], float dt);

#endif
