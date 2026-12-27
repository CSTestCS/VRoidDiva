#include "morph.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#define VRD_MAGIC 0x4D445256u /* "VRDM" */
#define VRD_VERSION_MIN 1
#define VRD_VERSION_MAX 5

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
        if (version >= 5)
        {
            avatar->has_eyes = (int)read_u32(&r);
            for (k = 0; k < 9; k++)
                avatar->head_rot[k] = read_f32(&r);
            for (k = 0; k < 6; k++)
                avatar->eye_center[k / 3][k % 3] = read_f32(&r);
        }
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
        if (version >= 5 && !r.failed)
        {
            mesh->eye_count = read_u32(&r);
            if (mesh->eye_count > mesh->morph_count)
                r.failed = 1;
            else
            {
                mesh->eye_slots = (uint32_t *)calloc(mesh->eye_count ? mesh->eye_count : 1, 4);
                mesh->eye_sides = (uint32_t *)calloc(mesh->eye_count ? mesh->eye_count : 1, 4);
                mesh->eye_weights = (float *)calloc(mesh->eye_count ? mesh->eye_count : 1, 4);
                if (!mesh->eye_slots || !mesh->eye_sides || !mesh->eye_weights)
                    r.failed = 1;
                for (j = 0; j < mesh->eye_count && !r.failed; j++)
                {
                    mesh->eye_slots[j] = read_u32(&r);
                    mesh->eye_sides[j] = read_u32(&r);
                    mesh->eye_weights[j] = read_f32(&r);
                    if (mesh->eye_slots[j] >= mesh->morph_count || mesh->eye_sides[j] > 1)
                        r.failed = 1;
                }
            }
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
            free(avatar->meshes[m].eye_slots);
            free(avatar->meshes[m].eye_sides);
            free(avatar->meshes[m].eye_weights);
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

void vrd_apply(const vrd_match *match, const void *original, void *out, const float state[VRD_STATE])
{
    const vrd_mesh *mesh = match->mesh;
    const vrd_avatar *avatar = match->avatar;
    size_t begin, end, j;
    int k, turned[2];

    vrd_range(match, &begin, &end);
    memcpy(out, original, end - begin);

    for (k = 0; k < 2; k++)
    {
        int i;
        turned[k] = 0;
        for (i = 0; i < 9; i++)
            turned[k] |= state[VRD_STATE_EYE(k) + i] != 0;
    }

    for (j = 0; j < mesh->morph_count; j++)
    {
        size_t at = match->first + (size_t)mesh->vertices[j] * match->stride - begin;
        float p[3];
        memcpy(p, (const uint8_t *)original + at, 12);
        for (k = 0; k < VRD_SHAPES; k++)
        {
            const float *d;
            if (state[k] == 0 || !mesh->deltas[k])
                continue;
            d = mesh->deltas[k] + j * 3;
            p[0] += d[0] * state[k];
            p[1] += d[1] * state[k];
            p[2] += d[2] * state[k];
        }
        memcpy((uint8_t *)out + at, p, 12);
    }

    /* Eyes: their vertices turn about the eye's centre, as the eye bone would turn them. */
    if (avatar && avatar->has_eyes && (turned[0] || turned[1]))
    {
        for (j = 0; j < mesh->eye_count; j++)
        {
            uint32_t side = mesh->eye_sides[j];
            const float *m = state + VRD_STATE_EYE(side), *c = avatar->eye_center[side];
            size_t at = match->first + (size_t)mesh->vertices[mesh->eye_slots[j]] * match->stride - begin;
            float p[3], d[3], w = mesh->eye_weights[j];
            if (!turned[side])
                continue;
            memcpy(p, (uint8_t *)out + at, 12);
            d[0] = p[0] - c[0];
            d[1] = p[1] - c[1];
            d[2] = p[2] - c[2];
            /* row vector times (M - I) */
            for (k = 0; k < 3; k++)
                p[k] += w * (d[0] * m[k] + d[1] * m[3 + k] + d[2] * m[6 + k]);
            memcpy((uint8_t *)out + at, p, 12);
        }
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
    if (k >= VRD_SHAPES)
        return 0.03f; /* eye turns */
    if (k >= VRD_LOOK_UP)
        return 0.05f;
    return 0.09f;
}

void vrd_smooth(float weights[VRD_STATE], const float target[VRD_STATE], float dt)
{
    int k;
    dt = clampf(dt, 0, 0.25f);
    for (k = 0; k < VRD_STATE; k++)
        weights[k] += (target[k] - weights[k]) * (1 - expf(-dt / shape_time(k)));
}

/* ------------------------------------------------------------------ face reading */

const uint32_t vrd_pose_bone_index[VRD_POSE_BONES] = {
    VRD_BONE_EYE_L, VRD_BONE_EYE_R,
    VRD_BONE_EYELID_L_A, VRD_BONE_EYELID_L_B, VRD_BONE_EYELID_R_A, VRD_BONE_EYELID_R_B,
    VRD_BONE_MABU_L_D, VRD_BONE_MABU_L_U, VRD_BONE_MABU_R_D, VRD_BONE_MABU_R_U,
    0x47, 0x55, /* tl_eyelashes_l_wj, tl_eyelashes_r_wj */
    VRD_BONE_MAYU_L, VRD_BONE_MAYU_R,
    VRD_BONE_KUTI_L, VRD_BONE_KUTI_R, VRD_BONE_KUTI_U, VRD_BONE_KUTI_D};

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

/* Makes the three rows of a 3x3 matrix orthonormal (Gram-Schmidt). */
static void orthonormalize(float m[9])
{
    float *x = m, *y = m + 3, *z = m + 6, len, d;
    int k;
    len = length3(x);
    if (!(len > 1e-6f))
        goto reset;
    for (k = 0; k < 3; k++)
        x[k] /= len;
    d = dot3(x, y);
    for (k = 0; k < 3; k++)
        y[k] -= d * x[k];
    len = length3(y);
    if (!(len > 1e-6f))
        goto reset;
    for (k = 0; k < 3; k++)
        y[k] /= len;
    z[0] = x[1] * y[2] - x[2] * y[1];
    z[1] = x[2] * y[0] - x[0] * y[2];
    z[2] = x[0] * y[1] - x[1] * y[0];
    return;
reset:
    memset(m, 0, 9 * sizeof(float));
    m[0] = m[4] = m[8] = 1;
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
        if (!isfinite(out[i * 3]) || !isfinite(out[i * 3 + 1]) || !isfinite(out[i * 3 + 2]))
            return 0;
    }
    orthonormalize(out);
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

/* A game face bone in the head's frame this frame; 0 if the game gave none. */
static int pose_bone(const vrd_pose *pose, int slot, float now[12])
{
    return pose->have_head && pose->have[slot] && relative(pose->head, pose->bones[slot], now);
}

/* How long the face has been on stage decides how fast neutral values are learned. */
static int learning(const vrd_face *face)
{
    return face->time < 3.0f;
}

/*
 * The neutral value of a measurement, learned while the performer is on stage: it moves toward
 * each new value at a limited speed, so it settles where the face spends most of its time and
 * a blink or a short expression hardly moves it. up/down: speed (per second) when the value is
 * above/below it; the first seconds learn ten times as fast.
 */
static float learn(vrd_face *face, int b, float value, float up, float down, float dt)
{
    float d, speed;
    if (!face->has_base[b])
    {
        face->base[b] = value;
        face->has_base[b] = 1;
        return value;
    }
    d = value - face->base[b];
    speed = (d > 0 ? up : down) * (learning(face) ? 10 : 1) * dt;
    face->base[b] += clampf(d, -speed, speed);
    return face->base[b];
}

/* The same for a rotation (axis rows): an average that follows slowly, slower still when far. */
static void learn_rotation(float base[9], int *has, const float now[9], float dt, float near_time, float far_time,
                           float near_angle, int fast)
{
    float t, a;
    int k;
    if (!*has)
    {
        memcpy(base, now, 9 * sizeof(float));
        *has = 1;
        return;
    }
    t = rotation_angle(now, base) < near_angle ? near_time : far_time;
    if (fast)
        t = 0.5f;
    a = 1 - expf(-clampf(dt, 0, 0.25f) / t);
    for (k = 0; k < 9; k++)
        base[k] += (now[k] - base[k]) * a;
    orthonormalize(base);
}

/* 0..1 from a signal and the largest value seen (never below its floor), with a small dead zone. */
static float normalized(vrd_face *face, int slot)
{
    float v = face->signal[slot];
    if (!isfinite(v) || v < 0)
        v = 0;
    if (v > face->range[slot])
        face->range[slot] = v;
    return clampf((v / face->range[slot] - 0.15f) / 0.75f, 0, 1);
}

/* Smallest movement each signal must reach before it counts as fully on (radians or metres). */
static const float g_signal_floor[VRD_SIG_COUNT] = {
    0.35f, 0.35f,   /* lid rotation */
    0.003f, 0.003f, /* lashes down */
    0.003f, 0.003f, /* rims together */
    0.004f, 0.004f, /* mouth corners up, down */
    0.004f, 0.004f, /* brows up, down */
    0.35f, 0.25f,   /* gaze yaw, pitch */
    1, 1};

void vrd_face_reset(vrd_face *face)
{
    memset(face, 0, sizeof(*face));
}

static int has(const vrd_avatar *avatar, int shape)
{
    return (avatar->shape_mask >> shape) & 1;
}

/* How far one eye closes: lid rotation, lashes coming down, rims coming together. */
static float eye_closure(vrd_face *face, const vrd_pose *pose, int right, float dt)
{
    int lid_a = right ? VRD_P_LID_RA : VRD_P_LID_LA, lid_b = right ? VRD_P_LID_RB : VRD_P_LID_LB;
    int rim_u = right ? VRD_P_RIM_RU : VRD_P_RIM_LU, rim_d = right ? VRD_P_RIM_RD : VRD_P_RIM_LD;
    int lash = right ? VRD_P_LASH_R : VRD_P_LASH_L;
    int sig_angle = right ? VRD_SIG_LID_ANGLE_R : VRD_SIG_LID_ANGLE_L;
    int sig_lash = right ? VRD_SIG_LASH_R : VRD_SIG_LASH_L, sig_rim = right ? VRD_SIG_RIM_R : VRD_SIG_RIM_L;
    float now[12], other[12], angle = 0, a, b, c;
    int i;

    for (i = 0; i < 2; i++)
    {
        int slot = i ? lid_b : lid_a, which = (right ? 2 : 0) + i;
        if (!pose_bone(pose, slot, now))
            continue;
        learn_rotation(face->lid_base[which], &face->has_lid_base[which], now, dt, 8.0f, 60.0f, 0.2f, learning(face));
        a = rotation_angle(now, face->lid_base[which]);
        if (a > angle)
            angle = a;
    }
    face->signal[sig_angle] = angle;

    face->signal[sig_lash] = 0;
    if (pose_bone(pose, lash, now))
    {
        float y = dot3(now + 9, face->up);
        /* open is the higher position: learn it from above faster than from below */
        float base = learn(face, right ? VRD_B_LASH_R : VRD_B_LASH_L, y, 0.0015f, 0.0003f, dt);
        face->signal[sig_lash] = base - y;
    }

    face->signal[sig_rim] = 0;
    if (pose_bone(pose, rim_u, now) && pose_bone(pose, rim_d, other))
    {
        float g[3] = {now[9] - other[9], now[10] - other[10], now[11] - other[11]};
        float gap = length3(g);
        float base = learn(face, right ? VRD_B_RIM_R : VRD_B_RIM_L, gap, 0.0015f, 0.0003f, dt);
        face->signal[sig_rim] = base - gap;
    }

    a = normalized(face, sig_angle);
    b = normalized(face, sig_lash);
    c = normalized(face, sig_rim);
    a = a > b ? a : b;
    return a > c ? a : c;
}

/*
 * An eye's turn from its neutral direction, in the head's frame (rows), and as object-space
 * (M - I) for the avatar's eye vertices. Returns 0 if the game gave no eye bone.
 */
static int eye_turn(vrd_face *face, const vrd_pose *pose, const vrd_avatar *avatar, int side, float dt,
                    float turn_head[9], float out[9])
{
    float now[12], g[9], t[9], m[9];
    float *base = face->eye_base[side];
    int i, j, k;

    memset(out, 0, 9 * sizeof(float));
    if (!pose_bone(pose, side ? VRD_P_EYE_R : VRD_P_EYE_L, now))
        return 0;
    learn_rotation(base, &face->has_eye_base[side], now, dt, 10.0f, 30.0f, 0.1f, learning(face));

    /* now = base * G  ->  G = base^T * now (rotations: inverse = transpose) */
    for (i = 0; i < 3; i++)
        for (j = 0; j < 3; j++)
        {
            g[i * 3 + j] = 0;
            for (k = 0; k < 3; k++)
                g[i * 3 + j] += base[k * 3 + i] * now[k * 3 + j];
        }

    /* At most 30 degrees: scale the turn down past it. */
    {
        float identity[9] = {1, 0, 0, 0, 1, 0, 0, 0, 1};
        float angle = rotation_angle(g, identity);
        if (angle > 0.52f)
        {
            float s = 0.52f / angle;
            for (k = 0; k < 9; k++)
                g[k] = identity[k] + (g[k] - identity[k]) * s;
            orthonormalize(g);
        }
    }
    memcpy(turn_head, g, sizeof(g));

    if (!avatar->has_eyes)
        return 1;
    /* object space: M = H^T * G * H, with H the head's rest rotation (object = head * H) */
    {
        const float *h = avatar->head_rot;
        for (i = 0; i < 3; i++)
            for (j = 0; j < 3; j++)
            {
                t[i * 3 + j] = 0;
                for (k = 0; k < 3; k++)
                    t[i * 3 + j] += h[k * 3 + i] * g[k * 3 + j];
            }
        for (i = 0; i < 3; i++)
            for (j = 0; j < 3; j++)
            {
                m[i * 3 + j] = 0;
                for (k = 0; k < 3; k++)
                    m[i * 3 + j] += t[i * 3 + k] * h[k * 3 + j];
            }
    }
    for (k = 0; k < 9; k++)
        out[k] = m[k] - ((k % 4) == 0 ? 1.0f : 0.0f);
    return 1;
}

void vrd_face_update(vrd_face *face, const vrd_avatar *avatar, const vrd_pose *pose, float dt)
{
    float out[VRD_STATE] = {0};
    float blink_l, blink_r, smile, frown, brow_up, brow_down, open = 0, closed, happy = 0;
    int k;

    if (!face->initialized)
    {
        memset(face, 0, sizeof(*face));
        for (k = 0; k < VRD_SIG_COUNT; k++)
            face->range[k] = g_signal_floor[k];
        face->initialized = 1;
    }
    if (!(dt >= 0) || dt > 0.25f)
        dt = 0.25f;

    /* Up in the head's frame: from the converter (exact), else from the head bone right now. */
    if (avatar->face_bone_count > 0)
        memcpy(face->up, avatar->up, sizeof(face->up));
    else if (pose->have_head)
    {
        float h[16], len;
        to_rows(pose->head, h);
        face->up[0] = h[1];
        face->up[1] = h[5];
        face->up[2] = h[9];
        len = length3(face->up);
        if (len > 1e-6f)
            for (k = 0; k < 3; k++)
                face->up[k] /= len;
    }

    /* Mouth: the lip bones' gap and width. */
    {
        float u[12], d[12], l[12], r[12];
        if (pose_bone(pose, VRD_P_KUTI_U, u) && pose_bone(pose, VRD_P_KUTI_D, d) &&
            pose_bone(pose, VRD_P_KUTI_L, l) && pose_bone(pose, VRD_P_KUTI_R, r))
        {
            float g[3] = {u[9] - d[9], u[10] - d[10], u[11] - d[11]};
            float w[3] = {l[9] - r[9], l[10] - r[10], l[11] - r[11]};
            face->signal[VRD_SIG_GAP] = length3(g);
            face->signal[VRD_SIG_WIDTH] = length3(w);
            vrd_mouth_update(&face->mouth, avatar, length3(g), length3(w), out);

            /* Mouth corners up or down (relative to the lips' centre, so an open jaw doesn't count). */
            {
                float centre = (dot3(u + 9, face->up) + dot3(d + 9, face->up)) * 0.5f;
                float corners = (dot3(l + 9, face->up) + dot3(r + 9, face->up)) * 0.5f - centre;
                float base = learn(face, VRD_B_CORNERS, corners, 0.0003f, 0.0003f, dt);
                face->signal[VRD_SIG_SMILE] = corners - base > 0 ? corners - base : 0;
                face->signal[VRD_SIG_FROWN] = base - corners > 0 ? base - corners : 0;
            }
        }
        else
            face->signal[VRD_SIG_SMILE] = face->signal[VRD_SIG_FROWN] = 0;
    }
    for (k = 0; k < VRD_VISEMES; k++)
        open += out[k];

    /* Brows up or down. */
    {
        float l[12], r[12];
        if (pose_bone(pose, VRD_P_BROW_L, l) && pose_bone(pose, VRD_P_BROW_R, r))
        {
            float brows = (dot3(l + 9, face->up) + dot3(r + 9, face->up)) * 0.5f;
            float base = learn(face, VRD_B_BROWS, brows, 0.0003f, 0.0003f, dt);
            face->signal[VRD_SIG_BROW_UP] = brows - base > 0 ? brows - base : 0;
            face->signal[VRD_SIG_BROW_DOWN] = base - brows > 0 ? base - brows : 0;
        }
        else
            face->signal[VRD_SIG_BROW_UP] = face->signal[VRD_SIG_BROW_DOWN] = 0;
    }
    smile = normalized(face, VRD_SIG_SMILE);
    frown = normalized(face, VRD_SIG_FROWN);
    brow_up = normalized(face, VRD_SIG_BROW_UP);
    brow_down = normalized(face, VRD_SIG_BROW_DOWN);

    /* Eyes: how far each closes. */
    blink_l = eye_closure(face, pose, 0, dt);
    blink_r = eye_closure(face, pose, 1, dt);

    /* Gaze: the eye vertices turn with the game's eyes; avatars with look shapes use those too. */
    {
        float yaw = 0, pitch = 0, g[9];
        int eyes = 0, e;
        for (e = 0; e < 2; e++)
        {
            if (!eye_turn(face, pose, avatar, e, dt, g, out + VRD_STATE_EYE(e)))
                continue;
            /* where the head's forward ends up */
            {
                float f[3];
                int i;
                for (i = 0; i < 3; i++)
                    f[i] = avatar->forward[0] * g[i] + avatar->forward[1] * g[3 + i] + avatar->forward[2] * g[6 + i];
                yaw += atan2f(dot3(f, avatar->left), dot3(f, avatar->forward));
                pitch += atan2f(dot3(f, face->up), dot3(f, avatar->forward));
            }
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
    /*
     * Winks: the game's two eyelids rarely match exactly, and following each one made the avatar
     * look lazy-eyed. Both eyes close together, unless one is (nearly) shut while the other is
     * clearly open.
     */
    {
        float hi = blink_l > blink_r ? blink_l : blink_r, lo = blink_l < blink_r ? blink_l : blink_r;
        if (!(hi >= VRD_WINK_CLOSED && hi - lo >= VRD_WINK_GAP))
            blink_l = blink_r = (blink_l + blink_r) * 0.5f;
    }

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
    for (k = VRD_SHAPES; k < VRD_STATE; k++)
        face->target[k] = isfinite(out[k]) ? out[k] : 0;
    vrd_smooth(face->weights, face->target, dt);
    face->time += dt;
}
