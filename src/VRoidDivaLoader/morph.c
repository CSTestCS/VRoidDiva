#include "morph.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#define VRD_MAGIC 0x4D445256u /* "VRDM" */
#define VRD_VERSION_MIN 1
#define VRD_VERSION_MAX 3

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

int vrd_load(const void *data, size_t size, vrd_avatar *avatar)
{
    reader r = {(const uint8_t *)data, size, 0, 0};
    uint32_t m, k, j, version;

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
    avatar->mesh_count = read_u32(&r);
    if (r.failed || (avatar->mesh_count == 0 && version < 3) || avatar->mesh_count > 4096)
        return -1;

    avatar->meshes = (vrd_mesh *)calloc(avatar->mesh_count ? avatar->mesh_count : 1, sizeof(vrd_mesh));
    if (!avatar->meshes)
        return -1;

    for (m = 0; m < avatar->mesh_count && !r.failed; m++)
    {
        vrd_mesh *mesh = &avatar->meshes[m];
        mesh->vertex_count = read_u32(&r);
        mesh->positions = (float *)read_array(&r, mesh->vertex_count, 12);
        mesh->morph_count = read_u32(&r);
        mesh->vertices = (uint32_t *)read_array(&r, mesh->morph_count, 4);
        for (k = 0; k < VRD_VISEMES; k++)
            mesh->deltas[k] = (float *)read_array(&r, mesh->morph_count, 12);

        if (r.failed)
            break;

        mesh->min_vertex = 0xFFFFFFFFu;
        mesh->max_vertex = 0;
        for (j = 0; j < mesh->morph_count; j++)
        {
            uint32_t v = mesh->vertices[j];
            if (v >= mesh->vertex_count)
            {
                r.failed = 1;
                break;
            }
            if (v < mesh->min_vertex)
                mesh->min_vertex = v;
            if (v > mesh->max_vertex)
                mesh->max_vertex = v;
        }
    }

    if (!r.failed && version >= 3)
    {
        avatar->body_object_id = read_u32(&r);
        avatar->table_count = read_u32(&r);
        avatar->bone_count = read_u32(&r);
        if (avatar->bone_count > 4096)
            r.failed = 1;
        if (!r.failed && avatar->bone_count)
        {
            avatar->bones = (vrd_bone *)calloc(avatar->bone_count, sizeof(vrd_bone));
            if (!avatar->bones)
                r.failed = 1;
            for (j = 0; j < avatar->bone_count && !r.failed; j++)
            {
                vrd_bone *bone = &avatar->bones[j];
                bone->index = read_u32(&r);
                bone->parent = read_u32(&r);
                bone->source = read_u32(&r);
                for (k = 0; k < 3; k++)
                    bone->local[k] = read_f32(&r);
                if (bone->index >= avatar->table_count || bone->parent >= avatar->table_count ||
                    bone->source >= avatar->table_count)
                    r.failed = 1;
            }
        }
    }

    if (r.failed)
    {
        vrd_free(avatar);
        return -1;
    }
    return 0;
}

int vrd_retarget(const vrd_avatar *avatar, float *table, uint32_t count)
{
    uint32_t b;
    if (!avatar->bone_count || count != avatar->table_count)
        return -1;

    for (b = 0; b < avatar->bone_count; b++)
    {
        const vrd_bone *bone = &avatar->bones[b];
        const float *parent = table + (size_t)bone->parent * 16;
        const float *source = table + (size_t)bone->source * 16;
        float *out = table + (size_t)bone->index * 16;
        float position[3];
        int row;

        for (row = 0; row < 3; row++)
            position[row] = parent[row * 4] * bone->local[0] + parent[row * 4 + 1] * bone->local[1] +
                            parent[row * 4 + 2] * bone->local[2] + parent[row * 4 + 3];
        for (row = 0; row < 3; row++)
        {
            out[row * 4] = source[row * 4];
            out[row * 4 + 1] = source[row * 4 + 1];
            out[row * 4 + 2] = source[row * 4 + 2];
            out[row * 4 + 3] = position[row];
        }
        out[12] = 0;
        out[13] = 0;
        out[14] = 0;
        out[15] = 1;
    }
    return (int)avatar->bone_count;
}

void vrd_free(vrd_avatar *avatar)
{
    uint32_t m, k;
    free(avatar->bones);
    avatar->bones = NULL;
    if (avatar->meshes)
    {
        for (m = 0; m < avatar->mesh_count; m++)
        {
            free(avatar->meshes[m].positions);
            free(avatar->meshes[m].vertices);
            for (k = 0; k < VRD_VISEMES; k++)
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

void vrd_apply(const vrd_match *match, const void *original, void *out, const float weights[VRD_VISEMES])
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
        for (k = 0; k < VRD_VISEMES; k++)
        {
            const float *d = mesh->deltas[k] + j * 3;
            if (weights[k] == 0)
                continue;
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

void vrd_mouth_update(vrd_avatar *avatar, float gap, float width, float out[VRD_VISEMES])
{
    vrd_mouth *mouth = &avatar->mouth;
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

void vrd_smooth(float weights[VRD_VISEMES], const float target[VRD_VISEMES], float dt)
{
    float a = 1 - expf(-clampf(dt, 0, 0.25f) / 0.035f);
    int k;
    for (k = 0; k < VRD_VISEMES; k++)
        weights[k] += (target[k] - weights[k]) * a;
}
