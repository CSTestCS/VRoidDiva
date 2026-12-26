/* Tests for the platform-independent lip sync code (src/VRoidDivaLoader/morph.c).
 * Build and run: cc -O2 -I src/VRoidDivaLoader tests/native/morph_test.c src/VRoidDivaLoader/morph.c -lm && ./a.out [file.vdm]
 */
#include "morph.h"

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int failures;
#define CHECK(c)                                                         \
    do                                                                   \
    {                                                                    \
        if (!(c))                                                        \
        {                                                                \
            printf("FAILED %s:%d: %s\n", __FILE__, __LINE__, #c);        \
            failures++;                                                  \
        }                                                                \
    } while (0)

typedef struct writer
{
    unsigned char *data;
    size_t size;
} writer;

static void put(writer *w, const void *p, size_t n)
{
    w->data = realloc(w->data, w->size + n);
    memcpy(w->data + w->size, p, n);
    w->size += n;
}
static void put_u32(writer *w, unsigned v) { put(w, &v, 4); }
static void put_f32(writer *w, float v) { put(w, &v, 4); }

#define N 300

/* One mesh of N vertices on a grid; vertices 100..199 move with the visemes. */
static writer make_file_at(float positions[N][3], float shift);
static writer make_file(float positions[N][3]) { return make_file_at(positions, 0); }

static writer make_file_at(float positions[N][3], float shift)
{
    writer w = {0};
    int i, k;
    put_u32(&w, 0x4D445256u);
    put_u32(&w, 2);
    put_u32(&w, 8003);
    put_u32(&w, 0);
    put_f32(&w, 0.004f);
    put_f32(&w, 0.040f);
    put_u32(&w, 3817);
    put_u32(&w, 1);
    put_u32(&w, N);
    for (i = 0; i < N; i++)
    {
        positions[i][0] = (float)(i % 17) * 0.01f - 0.08f;
        positions[i][1] = 1.5f + shift + (float)(i / 17) * 0.003f;
        positions[i][2] = 0.05f + (float)(i % 5) * 0.001f;
        put(&w, positions[i], 12);
    }
    put_u32(&w, 100);
    for (i = 100; i < 200; i++)
        put_u32(&w, (unsigned)i);
    for (k = 0; k < VRD_VISEMES; k++)
        for (i = 0; i < 100; i++)
        {
            put_f32(&w, 0.001f * (float)(k + 1));
            put_f32(&w, -0.002f * (float)(k + 1));
            put_f32(&w, 0.0005f * (float)i);
        }
    return w;
}

static void test_find_and_apply(size_t stride, size_t position_offset, size_t prefix)
{
    float positions[N][3];
    writer file = make_file(positions);
    vrd_avatar avatar;
    vrd_match match;
    size_t size = prefix + stride * N, begin, end, i;
    unsigned char *buffer = malloc(size), *out;
    float weights[VRD_VISEMES] = {0.5f, 0, 0, 0, 0.25f};

    CHECK(vrd_load(file.data, file.size, &avatar) == 0);
    CHECK(avatar.item_number == 8003 && avatar.mesh_count == 1 && avatar.object_set_id == 3817);

    /* Interleaved vertices with other attributes (filled with noise), after unrelated data. */
    for (i = 0; i < size; i++)
        buffer[i] = (unsigned char)(i * 131 + 7);
    for (i = 0; i < N; i++)
        memcpy(buffer + prefix + i * stride + position_offset, positions[i], 12);

    CHECK(vrd_find(&avatar, 1, buffer, size, &match) == 1);
    CHECK(match.stride == stride);
    CHECK(match.first == prefix + position_offset);

    vrd_range(&match, &begin, &end);
    CHECK(begin == match.first + 100 * stride);
    CHECK(end == match.first + 199 * stride + 12);

    out = malloc(end - begin);
    vrd_apply(&match, buffer + begin, out, weights);
    for (i = 0; i < N; i++)
    {
        size_t at = match.first + i * stride;
        float p[3];
        if (at < begin || at >= end)
            continue;
        memcpy(p, out + (at - begin), 12);
        if (i >= 100 && i < 200)
        {
            float ex = positions[i][0] + 0.5f * 0.001f + 0.25f * 0.005f;
            float ey = positions[i][1] - 0.5f * 0.002f - 0.25f * 0.010f;
            float ez = positions[i][2] + 0.75f * 0.0005f * (float)(i - 100);
            CHECK(fabsf(p[0] - ex) < 1e-6f && fabsf(p[1] - ey) < 1e-6f && fabsf(p[2] - ez) < 1e-6f);
        }
    }
    /* Bytes that are not morphed positions are untouched. */
    for (i = begin; i < end; i++)
    {
        size_t rel = (i - match.first) % stride;
        if (rel >= 12)
            CHECK(out[i - begin] == buffer[i]);
    }

    /* A buffer of some other object is not taken for ours. */
    positions[150][1] += 0.001f;
    memcpy(buffer + prefix + 150 * stride + position_offset, positions[150], 12);
    CHECK(vrd_find(&avatar, 1, buffer, size, &match) == 0);

    free(out);
    free(buffer);
    free(file.data);
    vrd_free(&avatar);
}

static void test_mouth(void)
{
    float positions[N][3];
    writer file = make_file(positions);
    vrd_avatar avatar;
    float w[VRD_VISEMES], sum;
    int k, best, frame;

    CHECK(vrd_load(file.data, file.size, &avatar) == 0);

    /* Closed mouth: nothing. */
    vrd_mouth_update(&avatar, 0.004f, 0.040f, w);
    for (k = 0, sum = 0; k < VRD_VISEMES; k++)
        sum += w[k];
    CHECK(sum < 0.01f);

#define BEST(gap, width)                                           \
    (vrd_mouth_update(&avatar, gap, width, w), best = 0,            \
     (void)({ for (k = 1; k < VRD_VISEMES; k++) if (w[k] > w[best]) best = k; }), best)

    /* Wide open at normal width: A (calibrates the largest opening). */
    CHECK(BEST(0.004f + 0.016f, 0.040f) == 0);
    CHECK(w[0] > 0.5f);
    /* Barely open and wide: I. */
    CHECK(BEST(0.004f + 0.004f, 0.046f) == 1);
    /* Barely open and narrow: U. */
    CHECK(BEST(0.004f + 0.004f, 0.034f) == 2);
    /* Half open, somewhat wide: E. */
    CHECK(BEST(0.004f + 0.009f, 0.0436f) == 3);
    /* Well open, narrow: O. */
    CHECK(BEST(0.004f + 0.011f, 0.035f) == 4);
    /* Closed again. */
    vrd_mouth_update(&avatar, 0.004f, 0.040f, w);
    for (k = 0, sum = 0; k < VRD_VISEMES; k++)
        sum += w[k];
    CHECK(sum < 0.01f);

    /* Smoothing reaches the target within a few frames at 60 fps. */
    {
        float cur[VRD_VISEMES] = {0}, target[VRD_VISEMES] = {1, 0, 0, 0, 0};
        for (frame = 0; frame < 10; frame++)
            vrd_smooth(cur, target, 1.0f / 60);
        CHECK(cur[0] > 0.95f);
    }

    /* Bad input does not produce NaNs. */
    vrd_mouth_update(&avatar, NAN, 0.04f, w);
    for (k = 0; k < VRD_VISEMES; k++)
        CHECK(w[k] == 0);

    free(file.data);
    vrd_free(&avatar);
}

static void test_corrupt(void)
{
    float positions[N][3];
    writer file = make_file(positions);
    vrd_avatar avatar;
    size_t cut;
    for (cut = 0; cut < file.size; cut += 97)
        CHECK(vrd_load(file.data, cut, &avatar) != 0);
    free(file.data);
}

static void test_real_file(const char *path)
{
    FILE *f = fopen(path, "rb");
    long size;
    void *data;
    vrd_avatar avatar;
    unsigned m;
    if (!f)
    {
        printf("cannot open %s\n", path);
        failures++;
        return;
    }
    fseek(f, 0, SEEK_END);
    size = ftell(f);
    fseek(f, 0, SEEK_SET);
    data = malloc(size);
    if (fread(data, 1, size, f) != (size_t)size)
        failures++;
    fclose(f);
    CHECK(vrd_load(data, size, &avatar) == 0);
    for (m = 0; m < avatar.mesh_count; m++)
    {
        /* Rebuild the mesh's vertex buffer as a 44-byte interleaved layout and find it again. */
        vrd_mesh *mesh = &avatar.meshes[m];
        size_t stride = 44, i;
        unsigned char *buffer = calloc(mesh->vertex_count, stride);
        vrd_match match;
        for (i = 0; i < mesh->vertex_count; i++)
            memcpy(buffer + i * stride + 8, mesh->positions + i * 3, 12);
        CHECK(vrd_find(&avatar, 1, buffer, mesh->vertex_count * stride, &match) == 1);
        CHECK(match.stride == stride);
        printf("%s mesh %u: %u vertices, %u morphed\n", path, m, mesh->vertex_count, mesh->morph_count);
        free(buffer);
    }

    /* Version 3: runtime retargeting runs on a table of the expected size and fills every bone. */
    CHECK(avatar.bone_count > 0 && avatar.table_count > avatar.bone_count);
    if (avatar.bone_count && avatar.table_count)
    {
        float *table = calloc(avatar.table_count, 64);
        uint32_t b;
        CHECK(vrd_retarget(&avatar, table, avatar.table_count - 1) == -1);
        CHECK(vrd_retarget(&avatar, table, avatar.table_count) == (int)avatar.bone_count);
        for (b = 0; b < avatar.bone_count; b++)
            CHECK(table[avatar.bones[b].index * 16 + 15] == 1);
        printf("%s: %u retargeted bones in a table of %u\n", path, avatar.bone_count, avatar.table_count);
        free(table);
    }
    vrd_free(&avatar);
    free(data);
}

/* Retarget math: rotation from the source, position from the parent and the local offset. */
static void test_retarget(void)
{
    vrd_avatar avatar;
    vrd_bone bones[2] = {{2, 0, 1, {0, 1, 0}}, {3, 2, 1, {0, 0, 2}}};
    float table[4 * 16] = {0};
    /* parent (entry 0): translated to (5, 10, 0), rotated 90 degrees about Z (x -> y) */
    float parent[16] = {0, -1, 0, 5, 1, 0, 0, 10, 0, 0, 1, 0, 0, 0, 0, 1};
    /* source (entry 1): rotated 90 degrees about X, translated far away (ignored) */
    float source[16] = {1, 0, 0, 100, 0, 0, -1, 100, 0, 1, 0, 100, 0, 0, 0, 1};
    memset(&avatar, 0, sizeof(avatar));
    avatar.bones = bones;
    avatar.bone_count = 2;
    avatar.table_count = 4;
    memcpy(table, parent, sizeof(parent));
    memcpy(table + 16, source, sizeof(source));
    CHECK(vrd_retarget(&avatar, table, 4) == 2);
    /* bone 2: parent maps (0,1,0) to (5-1, 10, 0) */
    CHECK(fabsf(table[2 * 16 + 3] - 4) < 1e-6f && fabsf(table[2 * 16 + 7] - 10) < 1e-6f && fabsf(table[2 * 16 + 11]) < 1e-6f);
    CHECK(table[2 * 16 + 6] == -1 && table[2 * 16 + 9] == 1 && table[2 * 16 + 15] == 1);
    /* bone 3: parent is bone 2 (source rotation about X): (0,0,2) -> (0,-2,0) from (4,10,0) */
    CHECK(fabsf(table[3 * 16 + 3] - 4) < 1e-6f && fabsf(table[3 * 16 + 7] - 8) < 1e-6f && fabsf(table[3 * 16 + 11]) < 1e-6f);
}

/* Two face meshes packed into one vertex buffer: both are found, each at its own offset. */
static void test_find_all(void)
{
    float a_positions[N][3], b_positions[N][3];
    writer a_file = make_file_at(a_positions, 0), b_file = make_file_at(b_positions, 0.25f);
    vrd_avatar avatars[2];
    vrd_match matches[4];
    size_t stride = 80, b_start = 64 + N * 80 + 160, size = b_start + N * 80, i;
    unsigned char *buffer = calloc(1, size);

    CHECK(vrd_load(a_file.data, a_file.size, &avatars[0]) == 0);
    CHECK(vrd_load(b_file.data, b_file.size, &avatars[1]) == 0);
    for (i = 0; i < N; i++)
    {
        memcpy(buffer + 64 + i * stride, a_positions[i], 12);
        memcpy(buffer + b_start + i * stride, b_positions[i], 12);
    }

    CHECK(vrd_find_all(avatars, 2, buffer, size, matches, 4) == 2);
    CHECK(matches[0].mesh == &avatars[0].meshes[0] && matches[0].first == 64 && matches[0].stride == stride);
    CHECK(matches[1].mesh == &avatars[1].meshes[0] && matches[1].first == b_start && matches[1].stride == stride);
    CHECK(vrd_find_all(avatars, 2, buffer, size, matches, 1) == 1); /* respects the limit */

    free(buffer);
    free(a_file.data);
    free(b_file.data);
    vrd_free(&avatars[0]);
    vrd_free(&avatars[1]);
}

int main(int argc, char **argv)
{
    int i;
    test_find_and_apply(12, 0, 0);
    test_find_and_apply(12, 0, 4096);
    test_find_and_apply(44, 0, 0);
    test_find_and_apply(56, 20, 1024);
    test_find_all();
    test_mouth();
    test_corrupt();
    test_retarget();
    for (i = 1; i < argc; i++)
        test_real_file(argv[i]);
    printf(failures ? "%d failure(s)\n" : "all morph tests passed\n", failures);
    return failures != 0;
}
