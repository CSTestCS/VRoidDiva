#include "morph.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#define VRD_MAGIC 0x4D445256u /* "VRDM" */
#define VRD_VERSION_MIN 1
#define VRD_VERSION_MAX 4

typedef struct reader
{
    const uint8_t *data;
    size_t size, at;
    int failed;
} reader;

static int read_bytes(reader *r, void *out, size_t count)
{
    if (r->failed || count > r->size - r->at)
    {
        r->failed = 1;
        return 0;
    }
    memcpy(out, r->data + r->at, count);
    r->at += count;
    return 1;
}

static uint32_t read_u32(reader *r)
{
    uint32_t v = 0;
    read_bytes(r, &v, 4);
    return v;
}

static float read_f32(reader *r)
{
    float v = 0;
    read_bytes(r, &v, 4);
    return v;
}

static void *read_array(reader *r, size_t count, size_t element)
{
    void *out;
    if (r->failed || count == 0 || count > (r->size - r->at) / element)
    {
        r->failed = 1;
        return NULL;
    }
    out = malloc(count * element);
    if (!out)
    {
        r->failed = 1;
        return NULL;
    }
    read_bytes(r, out, count * element);
    return out;
}

static void finish_mesh(vrd_mesh *mesh, reader *r)
{
    uint32_t j;
    double sum[3] = {0, 0, 0};
    mesh->min_vertex = 0xFFFFFFFFu;
    mesh->max_vertex = 0;
    for (j = 0; j < mesh->morph_count; j++)
    {
        uint32_t v = mesh->vertices[j];
        if (v >= mesh->vertex_count)
        {
            r->failed = 1;
            return;
        }
        if (v < mesh->min_vertex)
            mesh->min_vertex = v;
        if (v > mesh->max_vertex)
            mesh->max_vertex = v;
        sum[0] += mesh->positions[v * 3];
        sum[1] += mesh->positions[v * 3 + 1];
        sum[2] += mesh->positions[v * 3 + 2];
    }
    if (mesh->morph_count)
    {
        mesh->anchor[0] = (float)(sum[0] / mesh->morph_count);
        mesh->anchor[1] = (float)(sum[1] / mesh->morph_count);
        mesh->anchor[2] = (float)(sum[2] / mesh->morph_count);
    }
}

int vrd_load(const void *data, size_t size, vrd_avatar *avatar)
{
    reader r = {(const uint8_t *)data, size, 0, 0};
    uint32_t m, k, j, version, shape_count = VRD_VISEMES;

    memset(avatar, 0, sizeof(*avatar));
    if (read_u32(&r) != VRD_MAGIC)
        return -1;
    version = read_u32(&r);
    if (version < VRD_VERSION_MIN || version > VRD_VERSION_MAX)
        return -1;

    avatar->item_number = (int32_t)read_u32(&r);
    avatar->chara_index = (int32_t)read_u32(&r);
    avatar->rest_gap = read_f32(&r);
    avatar->rest_width = read_f32(&r);
    if (version >= 2)
        avatar->object_set_id = read_u32(&r);

    /* Head directions default to DIVA's own: up +Y, forward +Z, left +X. */
    avatar->up[1] = 1;
    avatar->forward[2] = 1;
    avatar->left[0] = 1;
    if (version >= 4)
    {
        shape_count = read_u32(&r);
        if (shape_count > 32)
            r.failed = 1;
        for (k = 0; k < 3; k++)
            avatar->up[k] = read_f32(&r);
        for (k = 0; k < 3; k++)
            avatar->forward[k] = read_f32(&r);
        for (k = 0; k < 3; k++)
            avatar->left[k] = read_f32(&r);
        avatar->face_bone_count = read_u32(&r);
        if (avatar->face_bone_count > VRD_FACE_BONES_MAX)
            r.failed = 1;
        for (j = 0; j < avatar->face_bone_count && !r.failed; j++)
        {
            avatar->face_bones[j].index = read_u32(&r);
            for (k = 0; k < 12; k++)
                avatar->face_bones[j].rest[k] = read_f32(&r);
        }
    }

    avatar->mesh_count = read_u32(&r);
    if (r.failed || avatar->mesh_count > 4096)
        return -1;

    avatar->meshes = (vrd_mesh *)calloc(avatar->mesh_count ? avatar->mesh_count : 1, sizeof(vrd_mesh));
    if (!avatar->meshes)
        return -1;

    for (m = 0; m < avatar->mesh_count && !r.failed; m++)
    {
        vrd_mesh *mesh = &avatar->meshes[m];
        uint32_t mask = (1u << VRD_VISEMES) - 1;
        mesh->vertex_count = read_u32(&r);
        mesh->positions = (float *)read_array(&r, mesh->vertex_count, 12);
        mesh->morph_count = read_u32(&r);
        mesh->vertices = (uint32_t *)read_array(&r, mesh->morph_count, 4);
        if (version >= 4)
            mask = read_u32(&r);
        for (k = 0; k < shape_count && !r.failed; k++)
        {
            float *deltas;
            if (!(mask & (1u << k)))
                continue;
            deltas = (float *)read_array(&r, mesh->morph_count, 12);
            if (k < VRD_SHAPES)
                mesh->deltas[k] = deltas;
            else
                free(deltas); /* a shape this DLL does not know */
        }
        if (r.failed)
            break;
        for (k = 0; k < VRD_SHAPES; k++)
        {
            if (mesh->deltas[k])
                avatar->shape_mask |= 1u << k;
        }
        finish_mesh(mesh, &r);
    }

    if (!r.failed && version >= 3)
    {
        uint32_t bones;
        avatar->body_object_id = read_u32(&r);
        avatar->table_count = read_u32(&r);
        bones = read_u32(&r);
        /* Version 3 files may list runtime-retargeted bones (no longer used): skip them. */
        if (bones > 4096 || (size_t)bones * 24 > r.size - r.at)
            r.failed = 1;
        else
            r.at += (size_t)bones * 24;
    }

    if (r.failed)
    {
        vrd_free(avatar);
        return -1;
    }
    return 0;
}

void vrd_free(vrd_avatar *avatar)
{
    uint32_t m, k;
    if (avatar->meshes)
    {
        for (m = 0; m < avatar->mesh_count; m++)
        {
            free(avatar->meshes[m].positions);
            free(avatar->meshes[m].vertices);
            for (k = 0; k < VRD_SHAPES; k++)
                free(avatar->meshes[m].deltas[k]);
        }
        free(avatar->meshes);
    }
    memset(avatar, 0, sizeof(*avatar));
}

static int same_position(const uint8_t *data, size_t size, size_t at, const float *position)
{
    return at <= size && size - at >= 12 && memcmp(data + at, position, 12) == 0;
}

/* Every vertex of the mesh must be at first + i * stride. */
static int verify(const vrd_mesh *mesh, const uint8_t *data, size_t size, size_t first, size_t stride)
{
    uint32_t i;
    if (first + (size_t)(mesh->vertex_count - 1) * stride + 12 > size)
        return 0;
    for (i = 0; i < mesh->vertex_count; i++)
    {
        if (memcmp(data + first + (size_t)i * stride, mesh->positions + (size_t)i * 3, 12) != 0)
            return 0;
    }
    return 1;
}

static int find_mesh(const vrd_mesh *mesh, const uint8_t *data, size_t size, size_t *first, size_t *stride)
{
    size_t at, s;
    uint32_t x0;

    if (mesh->vertex_count < 2 || size < (size_t)mesh->vertex_count * 12)
        return 0;

    memcpy(&x0, mesh->positions, 4);
    for (at = 0; at + (size_t)mesh->vertex_count * 12 <= size; at += 4)
    {
        uint32_t word;
        memcpy(&word, data + at, 4);
        if (word != x0 || !same_position(data, size, at, mesh->positions))
            continue;

        /* Candidate vertex 0: the stride is where vertex 1 follows (positions-only or interleaved). */
        for (s = 12; s <= 256; s += 4)
        {
            if (same_position(data, size, at + s, mesh->positions + 3) && verify(mesh, data, size, at, s))
            {
                *first = at;
                *stride = s;
                return 1;
            }
        }
    }
    return 0;
}

int vrd_find(vrd_avatar *avatars, int avatar_count, const void *data, size_t size, vrd_match *match)
{
    int a;
    uint32_t m;
    for (a = 0; a < avatar_count; a++)
    {
        for (m = 0; m < avatars[a].mesh_count; m++)
        {
            size_t first, stride;
            if (find_mesh(&avatars[a].meshes[m], (const uint8_t *)data, size, &first, &stride))
            {
                match->avatar = &avatars[a];
                match->mesh = &avatars[a].meshes[m];
                match->first = first;
                match->stride = stride;
                return 1;
            }
        }
    }
    return 0;
}

int vrd_find_all(vrd_avatar *avatars, int avatar_count, const void *data, size_t size, vrd_match *matches, int max)
{
    int a, found = 0;
    uint32_t m;
    for (a = 0; a < avatar_count && found < max; a++)
    {
        for (m = 0; m < avatars[a].mesh_count && found < max; m++)
        {
            size_t first, stride;
            if (find_mesh(&avatars[a].meshes[m], (const uint8_t *)data, size, &first, &stride))
            {
                matches[found].avatar = &avatars[a];
                matches[found].mesh = &avatars[a].meshes[m];
                matches[found].first = first;
                matches[found].stride = stride;
                found++;
            }
        }
    }
    return found;
}

void vrd_range(const vrd_match *match, size_t *begin, size_t *end)
{
    *begin = match->first + (size_t)match->mesh->min_vertex * match->stride;
    *end = match->first + (size_t)match->mesh->max_vertex * match->stride + 12;
}

void vrd_apply(const vrd_match *match, const void *original, void *out, const float weights[VRD_SHAPES])
{
    const vrd_mesh *mesh = match->mesh;
    size_t begin, end, j;
    int k;

    vrd_range(match, &begin, &end);
    memcpy(out, original, end - begin);

    for (j = 0; j < mesh->morph_count; j++)
    {
        size_t at = match->first + (size_t)mesh->vertices[j] * match->stride - begin;
        float p[3];
        memcpy(p, (const uint8_t *)original + at, 12);
        for (k = 0; k < VRD_SHAPES; k++)
        {
            const float *d;
            if (weights[k] == 0 || !mesh->deltas[k])
                continue;
            d = mesh->deltas[k] + j * 3;
            p[0] += d[0] * weights[k];
            p[1] += d[1] * weights[k];
            p[2] += d[2] * weights[k];
        }
        memcpy((uint8_t *)out + at, p, 12);
    }
}

static float clampf(float v, float lo, float hi)
{
    return v < lo ? lo : v > hi ? hi : v;
}

/*
 * Mouth shapes as (opening relative to the largest opening, width change in units of 15%).
 * A opens fully at normal width, I is barely open and wide, U barely open and narrow,
 * E half open and somewhat wide, O well open and narrow.
 */
static const float g_shape_open[VRD_VISEMES] = {1.00f, 0.25f, 0.25f, 0.55f, 0.70f};
static const float g_shape_width[VRD_VISEMES] = {0.00f, 1.00f, -1.00f, 0.60f, -0.80f};

void vrd_mouth_update(vrd_mouth *mouth, const vrd_avatar *avatar, float gap, float width, float out[VRD_VISEMES])
{
    float open, open_n, y, total = 0, score[VRD_VISEMES];
    int k;

    if (!(gap >= 0) || !(width > 0) || !isfinite(gap) || !isfinite(width))
    {
        for (k = 0; k < VRD_VISEMES; k++)
            out[k] = 0;
        return;
    }

    if (!mouth->initialized)
    {
        /* The stock bind pose (closed mouth) gives the starting point, rescaled to this character. */
        float scale = avatar->rest_width > 0 ? width / avatar->rest_width : 1;
        if (!(scale > 0.5f && scale < 2.0f))
            scale = 1;
        mouth->gap_min = avatar->rest_gap > 0 ? avatar->rest_gap * scale : gap;
        if (gap < mouth->gap_min)
            mouth->gap_min = gap;
        mouth->width_ref = avatar->rest_width > 0 ? avatar->rest_width * scale : width;
        mouth->open_max = 0.30f * mouth->width_ref;
        mouth->initialized = 1;
    }

    if (gap < mouth->gap_min)
        mouth->gap_min = gap;

    open = gap - mouth->gap_min;
    if (open > mouth->open_max)
        mouth->open_max = open;
    open_n = clampf(open / mouth->open_max, 0, 1);

    /* The relaxed width follows slowly while the mouth is closed. */
    if (open_n < 0.08f)
        mouth->width_ref += (width - mouth->width_ref) * 0.02f;

    y = clampf((width - mouth->width_ref) / (0.15f * mouth->width_ref), -1.5f, 1.5f);

    for (k = 0; k < VRD_VISEMES; k++)
    {
        float dx = open_n - g_shape_open[k], dy = y - g_shape_width[k];
        score[k] = expf(-(dx * dx + dy * dy) / (2 * 0.35f * 0.35f));
        total += score[k];
    }

    for (k = 0; k < VRD_VISEMES; k++)
    {
        /* Each shape reaches full strength once the mouth is open as far as that shape opens. */
        float strength = clampf((open_n - 0.03f) / (g_shape_open[k] - 0.03f), 0, 1);
        out[k] = total > 0 ? score[k] / total * strength : 0;
    }
}

/* Seconds for a shape to move most of the way to its target. */
static float shape_time(int k)
{
    if (k < VRD_VISEMES)
        return 0.035f;
    if (k <= VRD_BLINK_R)
        return 0.025f;
    if (k >= VRD_LOOK_UP)
        return 0.05f;
    return 0.09f;
}

void vrd_smooth(float weights[VRD_SHAPES], const float target[VRD_SHAPES], float dt)
{
    int k;
    dt = clampf(dt, 0, 0.25f);
    for (k = 0; k < VRD_SHAPES; k++)
        weights[k] += (target[k] - weights[k]) * (1 - expf(-dt / shape_time(k)));
}

/* ------------------------------------------------------------------ face reading */

/* A 4x4 matrix in row-vector layout (axes in rows 0-2, position in row 3). */
static void to_rows(const float in[16], float out[16])
{
    int i, j;
    if (in[3] == 0 && in[7] == 0 && in[11] == 0)
    {
        memcpy(out, in, 16 * sizeof(float));
        return;
    }
    for (i = 0; i < 4; i++)
        for (j = 0; j < 4; j++)
            out[i * 4 + j] = in[j * 4 + i];
}

void vrd_transform_point(const float m[16], const float p[3], float out[3])
{
    float r[16];
    int k;
    to_rows(m, r);
    for (k = 0; k < 3; k++)
        out[k] = p[0] * r[k] + p[1] * r[4 + k] + p[2] * r[8 + k] + r[12 + k];
}

static float dot3(const float a[3], const float b[3])
{
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
}

static float length3(const float a[3])
{
    return sqrtf(dot3(a, a));
}

/*
 * bone * inverse(head), both row-vector matrices: the bone in the head's frame. Out: 12 floats
 * (axis rows normalised, position row).
 */
static int relative(const float head_in[16], const float bone_in[16], float out[12])
{
    float h[16], b[16], inv[9], det;
    int i, k;
    to_rows(head_in, h);
    to_rows(bone_in, b);

    det = h[0] * (h[5] * h[10] - h[6] * h[9]) - h[1] * (h[4] * h[10] - h[6] * h[8]) + h[2] * (h[4] * h[9] - h[5] * h[8]);
    if (!(fabsf(det) > 1e-12f) || !isfinite(det))
        return 0;
    inv[0] = (h[5] * h[10] - h[6] * h[9]) / det;
    inv[1] = (h[2] * h[9] - h[1] * h[10]) / det;
    inv[2] = (h[1] * h[6] - h[2] * h[5]) / det;
    inv[3] = (h[6] * h[8] - h[4] * h[10]) / det;
    inv[4] = (h[0] * h[10] - h[2] * h[8]) / det;
    inv[5] = (h[2] * h[4] - h[0] * h[6]) / det;
    inv[6] = (h[4] * h[9] - h[5] * h[8]) / det;
    inv[7] = (h[1] * h[8] - h[0] * h[9]) / det;
    inv[8] = (h[0] * h[5] - h[1] * h[4]) / det;

    for (i = 0; i < 4; i++)
    {
        float row[3];
        if (i < 3)
        {
            row[0] = b[i * 4];
            row[1] = b[i * 4 + 1];
            row[2] = b[i * 4 + 2];
        }
        else
        {
            row[0] = b[12] - h[12];
            row[1] = b[13] - h[13];
            row[2] = b[14] - h[14];
        }
        for (k = 0; k < 3; k++)
            out[i * 3 + k] = row[0] * inv[k] + row[1] * inv[3 + k] + row[2] * inv[6 + k];
        if (i < 3)
        {
            float len = length3(out + i * 3);
            if (len > 1e-6f)
            {
                out[i * 3] /= len;
                out[i * 3 + 1] /= len;
                out[i * 3 + 2] /= len;
            }
        }
    }
    return 1;
}

/* Angle (radians) between two rotations given as axis rows (9 floats each). */
static float rotation_angle(const float *a, const float *b)
{
    /* trace(A * B^T) = sum of dot products of matching rows */
    float trace = dot3(a, b) + dot3(a + 3, b + 3) + dot3(a + 6, b + 6);
    return acosf(clampf((trace - 1) * 0.5f, -1, 1));
}

int vrd_face_bone_slot(const vrd_avatar *avatar, uint32_t index)
{
    uint32_t i;
    for (i = 0; i < avatar->face_bone_count; i++)
    {
        if (avatar->face_bones[i].index == index)
            return (int)i;
    }
    return -1;
}

/* Current bone in the head's frame and its rest; 0 if the game or the converter lacks it. */
static int face_bone(const vrd_avatar *avatar, const vrd_pose *pose, uint32_t index, float now[12], const float **rest)
{
    int slot = vrd_face_bone_slot(avatar, index);
    if (slot < 0 || !pose->have_head || !pose->have[slot])
        return 0;
    if (!relative(pose->head, pose->bones[slot], now))
        return 0;
    *rest = avatar->face_bones[slot].rest;
    return 1;
}

/* Movement of a bone from rest along a head direction (metres), or 0. */
static float moved_along(const vrd_avatar *avatar, const vrd_pose *pose, uint32_t index, const float dir[3], int *ok)
{
    float now[12], d[3];
    const float *rest;
    if (!face_bone(avatar, pose, index, now, &rest))
        return 0;
    d[0] = now[9] - rest[9];
    d[1] = now[10] - rest[10];
    d[2] = now[11] - rest[11];
    *ok = 1;
    return dot3(d, dir);
}

/* How far an eye's lids close: lid rotation, lid movement and the rims coming together. */
static void eye_signals(vrd_face *face, const vrd_avatar *avatar, const vrd_pose *pose, int right)
{
    uint32_t lid_a = right ? VRD_BONE_EYELID_R_A : VRD_BONE_EYELID_L_A;
    uint32_t lid_b = right ? VRD_BONE_EYELID_R_B : VRD_BONE_EYELID_L_B;
    uint32_t rim_u = right ? VRD_BONE_MABU_R_U : VRD_BONE_MABU_L_U;
    uint32_t rim_d = right ? VRD_BONE_MABU_R_D : VRD_BONE_MABU_L_D;
    float now[12], other[12], angle = 0, move = 0, rim = 0;
    const float *rest, *rest_other;

    if (face_bone(avatar, pose, lid_a, now, &rest))
    {
        float d[3] = {now[9] - rest[9], now[10] - rest[10], now[11] - rest[11]};
        angle += rotation_angle(now, rest);
        move += length3(d);
    }
    if (face_bone(avatar, pose, lid_b, now, &rest))
    {
        float d[3] = {now[9] - rest[9], now[10] - rest[10], now[11] - rest[11]};
        angle += rotation_angle(now, rest);
        move += length3(d);
    }
    if (face_bone(avatar, pose, rim_u, now, &rest) && face_bone(avatar, pose, rim_d, other, &rest_other))
    {
        float g[3] = {now[9] - other[9], now[10] - other[10], now[11] - other[11]};
        float g0[3] = {rest[9] - rest_other[9], rest[10] - rest_other[10], rest[11] - rest_other[11]};
        rim = length3(g0) - length3(g);
        if (rim < 0)
            rim = 0;
    }

    face->signal[right ? VRD_SIG_LID_ANGLE_R : VRD_SIG_LID_ANGLE_L] = angle;
    face->signal[right ? VRD_SIG_LID_MOVE_R : VRD_SIG_LID_MOVE_L] = move;
    face->signal[right ? VRD_SIG_RIM_R : VRD_SIG_RIM_L] = rim;
}

/* 0..1 from a signal and the largest value seen (never below its floor), with a small dead zone. */
static float normalized(vrd_face *face, int slot)
{
    float v = face->signal[slot];
    if (v > face->range[slot])
        face->range[slot] = v;
    return clampf((v / face->range[slot] - 0.15f) / 0.75f, 0, 1);
}

/* Smallest movement each signal must reach before it counts as fully on (radians or metres). */
static const float g_signal_floor[VRD_SIG_COUNT] = {
    0.35f, 0.35f, 0.004f, 0.004f, /* lid angle, lid movement */
    0.004f, 0.004f,               /* rims */
    0.004f, 0.004f,               /* mouth corners up, down */
    0.004f, 0.004f,               /* brows up, down */
    0.35f, 0.25f,                 /* gaze yaw, pitch */
    1, 1
};

void vrd_face_reset(vrd_face *face)
{
    int k;
    face->mouth.initialized = 0;
    for (k = 0; k < VRD_SHAPES; k++)
        face->target[k] = 0;
}

static int has(const vrd_avatar *avatar, int shape)
{
    return (avatar->shape_mask >> shape) & 1;
}

void vrd_face_update(vrd_face *face, const vrd_avatar *avatar, const vrd_pose *pose, float dt)
{
    float out[VRD_SHAPES] = {0};
    float blink_l = 0, blink_r = 0, smile, frown, brow_up, brow_down, open = 0, closed, happy = 0;
    int k, ok;

    if (!face->initialized)
    {
        memset(face, 0, sizeof(*face));
        for (k = 0; k < VRD_SIG_COUNT; k++)
            face->range[k] = g_signal_floor[k];
        face->initialized = 1;
    }

    /* Mouth: the lip bones' gap and width (as before). */
    {
        float u[12], d[12], l[12], r[12];
        const float *rest;
        if (face_bone(avatar, pose, VRD_BONE_KUTI_U, u, &rest) && face_bone(avatar, pose, VRD_BONE_KUTI_D, d, &rest) &&
            face_bone(avatar, pose, VRD_BONE_KUTI_L, l, &rest) && face_bone(avatar, pose, VRD_BONE_KUTI_R, r, &rest))
        {
            float g[3] = {u[9] - d[9], u[10] - d[10], u[11] - d[11]};
            float w[3] = {l[9] - r[9], l[10] - r[10], l[11] - r[11]};
            face->signal[VRD_SIG_GAP] = length3(g);
            face->signal[VRD_SIG_WIDTH] = length3(w);
            vrd_mouth_update(&face->mouth, avatar, length3(g), length3(w), out);
        }
    }
    for (k = 0; k < VRD_VISEMES; k++)
        open += out[k];

    /* Eyes: how far each closes. */
    eye_signals(face, avatar, pose, 0);
    eye_signals(face, avatar, pose, 1);
    {
        float a = normalized(face, VRD_SIG_LID_ANGLE_L), m = normalized(face, VRD_SIG_LID_MOVE_L), rim = normalized(face, VRD_SIG_RIM_L);
        blink_l = a > m ? a : m;
        blink_l = blink_l > rim ? blink_l : rim;
        a = normalized(face, VRD_SIG_LID_ANGLE_R);
        m = normalized(face, VRD_SIG_LID_MOVE_R);
        rim = normalized(face, VRD_SIG_RIM_R);
        blink_r = a > m ? a : m;
        blink_r = blink_r > rim ? blink_r : rim;
    }

    /* Mouth corners up (smile) or down; brows up or down. */
    {
        float corners = 0, brows = 0;
        int corner_count = 0, brow_count = 0;
        ok = 0;
        corners += moved_along(avatar, pose, VRD_BONE_KUTI_L, avatar->up, &ok);
        corner_count += ok;
        ok = 0;
        corners += moved_along(avatar, pose, VRD_BONE_KUTI_R, avatar->up, &ok);
        corner_count += ok;
        ok = 0;
        brows += moved_along(avatar, pose, VRD_BONE_MAYU_L, avatar->up, &ok);
        brow_count += ok;
        ok = 0;
        brows += moved_along(avatar, pose, VRD_BONE_MAYU_R, avatar->up, &ok);
        brow_count += ok;
        if (corner_count)
            corners /= corner_count;
        if (brow_count)
            brows /= brow_count;
        face->signal[VRD_SIG_SMILE] = corners > 0 ? corners : 0;
        face->signal[VRD_SIG_FROWN] = corners < 0 ? -corners : 0;
        face->signal[VRD_SIG_BROW_UP] = brows > 0 ? brows : 0;
        face->signal[VRD_SIG_BROW_DOWN] = brows < 0 ? -brows : 0;
    }
    smile = normalized(face, VRD_SIG_SMILE);
    frown = normalized(face, VRD_SIG_FROWN);
    brow_up = normalized(face, VRD_SIG_BROW_UP);
    brow_down = normalized(face, VRD_SIG_BROW_DOWN);

    /* Gaze, for avatars whose eyes look with blend shapes (bone eyes follow the eye bones). */
    {
        float yaw = 0, pitch = 0;
        int eyes = 0, e;
        for (e = 0; e < 2; e++)
        {
            float now[12], f[3], turned[3];
            const float *rest;
            int i;
            if (!face_bone(avatar, pose, e ? VRD_BONE_EYE_R : VRD_BONE_EYE_L, now, &rest))
                continue;
            /* forward in rest-bone coordinates, then out through the current bone */
            for (i = 0; i < 3; i++)
                f[i] = dot3(avatar->forward, rest + i * 3);
            for (i = 0; i < 3; i++)
                turned[i] = f[0] * now[i] + f[1] * now[3 + i] + f[2] * now[6 + i];
            yaw += atan2f(dot3(turned, avatar->left), dot3(turned, avatar->forward));
            pitch += atan2f(dot3(turned, avatar->up), dot3(turned, avatar->forward));
            eyes++;
        }
        if (eyes)
        {
            yaw /= eyes;
            pitch /= eyes;
        }
        face->signal[VRD_SIG_YAW] = yaw;
        face->signal[VRD_SIG_PITCH] = pitch;
        out[VRD_LOOK_LEFT] = clampf(yaw / g_signal_floor[VRD_SIG_YAW], 0, 1);
        out[VRD_LOOK_RIGHT] = clampf(-yaw / g_signal_floor[VRD_SIG_YAW], 0, 1);
        out[VRD_LOOK_UP] = clampf(pitch / g_signal_floor[VRD_SIG_PITCH], 0, 1);
        out[VRD_LOOK_DOWN] = clampf(-pitch / g_signal_floor[VRD_SIG_PITCH], 0, 1);
    }

    /*
     * Expressions. A smile with closed eyes is "happy" (VRoid's happy closes the eyes itself, so the
     * blink gives way to it); a smile with open eyes is "relaxed".
     */
    closed = blink_l < blink_r ? blink_l : blink_r;
    if (has(avatar, VRD_HAPPY))
    {
        happy = smile < closed ? smile : closed;
        blink_l -= happy;
        blink_r -= happy;
    }
    out[VRD_HAPPY] = happy;
    out[VRD_RELAXED] = has(avatar, VRD_RELAXED) ? smile - happy : 0;
    if (!has(avatar, VRD_RELAXED) && has(avatar, VRD_HAPPY) && out[VRD_HAPPY] < smile * 0.5f)
        out[VRD_HAPPY] = smile * 0.5f;
    out[VRD_ANGRY] = brow_down * (1 - smile);
    out[VRD_SAD] = clampf(frown * 0.8f + frown * brow_up * 0.4f, 0, 1);
    out[VRD_SURPRISED] = clampf(brow_up - frown, 0, 1) * 0.8f;

    /* Expressions soften while singing, so they don't fight the mouth shapes. */
    {
        float soften = 1 - 0.4f * clampf(open, 0, 1);
        for (k = VRD_HAPPY; k <= VRD_SURPRISED; k++)
            out[k] *= soften;
    }

    /* Blinks: both eyes together, the difference with the one-eye shapes when the avatar has them. */
    if (has(avatar, VRD_BLINK_L) && has(avatar, VRD_BLINK_R))
    {
        float both = has(avatar, VRD_BLINK) ? (blink_l < blink_r ? blink_l : blink_r) : 0;
        out[VRD_BLINK] = both;
        out[VRD_BLINK_L] = blink_l - both;
        out[VRD_BLINK_R] = blink_r - both;
    }
    else
        out[VRD_BLINK] = (blink_l + blink_r) * 0.5f;

    for (k = 0; k < VRD_SHAPES; k++)
        face->target[k] = has(avatar, k) ? clampf(out[k], 0, 1) : 0;
    vrd_smooth(face->weights, face->target, dt);
}
