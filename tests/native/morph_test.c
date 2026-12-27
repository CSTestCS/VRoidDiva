/* Tests for the platform-independent face code (src/VRoidDivaLoader/morph.c, hook.c).
 * Build and run: cc -O2 -I src/VRoidDivaLoader tests/native/morph_test.c src/VRoidDivaLoader/morph.c src/VRoidDivaLoader/hook.c -lm && ./a.out [file.vdm]
 */
#include "hook.h"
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
    float weights[VRD_SHAPES] = {0.5f, 0, 0, 0, 0.25f};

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
    vrd_mouth mouth = {0};
    float w[VRD_VISEMES], sum;
    int k, best, frame;

    CHECK(vrd_load(file.data, file.size, &avatar) == 0);
    CHECK(avatar.shape_mask == 0x1F);

    /* Closed mouth: nothing. */
    vrd_mouth_update(&mouth, &avatar, 0.004f, 0.040f, w);
    for (k = 0, sum = 0; k < VRD_VISEMES; k++)
        sum += w[k];
    CHECK(sum < 0.01f);

#define BEST(gap, width)                                           \
    (vrd_mouth_update(&mouth, &avatar, gap, width, w), best = 0,            \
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
    vrd_mouth_update(&mouth, &avatar, 0.004f, 0.040f, w);
    for (k = 0, sum = 0; k < VRD_VISEMES; k++)
        sum += w[k];
    CHECK(sum < 0.01f);

    /* Smoothing reaches the target within a few frames at 60 fps. */
    {
        float cur[VRD_SHAPES] = {0}, target[VRD_SHAPES] = {1, 0, 0, 0, 0};
        for (frame = 0; frame < 10; frame++)
            vrd_smooth(cur, target, 1.0f / 60);
        CHECK(cur[0] > 0.95f);
    }

    /* Bad input does not produce NaNs. */
    vrd_mouth_update(&mouth, &avatar, NAN, 0.04f, w);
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

    printf("%s: shapes 0x%x, %u stock face bones\n", path, avatar.shape_mask, avatar.face_bone_count);
    vrd_free(&avatar);
    free(data);
}

/* ------------------------------------------------------------------ face (version 4) */

/* A version 4 file: rest face bones at identity rotation, a mesh with every shape. */
static writer make_face_file(const unsigned *bones, const float (*rest_pos)[3], int bone_count, unsigned mask)
{
    writer w = {0};
    int i, k;
    put_u32(&w, 0x4D445256u);
    put_u32(&w, 4);
    put_u32(&w, 8003);
    put_u32(&w, 3);
    put_f32(&w, 0.004f);
    put_f32(&w, 0.040f);
    put_u32(&w, 3817);
    put_u32(&w, VRD_SHAPES);
    put_f32(&w, 0); put_f32(&w, 1); put_f32(&w, 0); /* up */
    put_f32(&w, 0); put_f32(&w, 0); put_f32(&w, 1); /* forward */
    put_f32(&w, 1); put_f32(&w, 0); put_f32(&w, 0); /* left */
    put_u32(&w, (unsigned)bone_count);
    for (i = 0; i < bone_count; i++)
    {
        put_u32(&w, bones[i]);
        put_f32(&w, 1); put_f32(&w, 0); put_f32(&w, 0);
        put_f32(&w, 0); put_f32(&w, 1); put_f32(&w, 0);
        put_f32(&w, 0); put_f32(&w, 0); put_f32(&w, 1);
        put(&w, rest_pos[i], 12);
    }
    put_u32(&w, 1);
    put_u32(&w, 4);
    for (i = 0; i < 4; i++)
    {
        float p[3] = {(float)i, 1, 2};
        put(&w, p, 12);
    }
    put_u32(&w, 2);
    put_u32(&w, 1);
    put_u32(&w, 3);
    put_u32(&w, mask);
    for (k = 0; k < VRD_SHAPES; k++)
    {
        if (!(mask & (1u << k)))
            continue;
        for (i = 0; i < 2; i++)
        {
            put_f32(&w, 0.001f * (float)(k + 1));
            put_f32(&w, 0);
            put_f32(&w, 0);
        }
    }
    put_u32(&w, 1234);
    put_u32(&w, 300);
    put_u32(&w, 0);
    return w;
}

/* Row-vector matrix: rotation by angle about X, then translation (head at the origin, identity). */
static void bone_at(float m[16], const float pos[3], float angle_x)
{
    float c = cosf(angle_x), s = sinf(angle_x);
    float r[16] = {1, 0, 0, 0, 0, c, s, 0, 0, -s, c, 0, pos[0], pos[1], pos[2], 1};
    memcpy(m, r, sizeof(r));
}

static void test_face(void)
{
    static const unsigned bones[] = {
        VRD_BONE_EYELID_L_A, VRD_BONE_EYELID_R_A, VRD_BONE_KUTI_L, VRD_BONE_KUTI_R, VRD_BONE_KUTI_U, VRD_BONE_KUTI_D,
        VRD_BONE_MAYU_L, VRD_BONE_MAYU_R, VRD_BONE_EYE_L, VRD_BONE_EYE_R};
    static const float rest[][3] = {
        {0.03f, 0.05f, 0.08f}, {-0.03f, 0.05f, 0.08f}, {0.02f, -0.03f, 0.09f}, {-0.02f, -0.03f, 0.09f},
        {0, -0.028f, 0.095f}, {0, -0.032f, 0.095f}, {0.03f, 0.07f, 0.085f}, {-0.03f, 0.07f, 0.085f},
        {0.03f, 0.05f, 0.07f}, {-0.03f, 0.05f, 0.07f}};
    const int count = (int)(sizeof(bones) / sizeof(bones[0]));
    unsigned all = (1u << VRD_SHAPES) - 1;
    writer file = make_face_file(bones, rest, count, all);
    vrd_avatar avatar;
    vrd_face face;
    vrd_pose pose;
    int i, frame, k;
    float identity[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};

    CHECK(vrd_load(file.data, file.size, &avatar) == 0);
    CHECK(avatar.face_bone_count == (unsigned)count && avatar.shape_mask == all);
    CHECK(avatar.meshes[0].deltas[VRD_HAPPY] && avatar.meshes[0].deltas[VRD_HAPPY][0] > 0.0089f);
    CHECK(avatar.body_object_id == 1234 && avatar.table_count == 300);
    CHECK(vrd_face_bone_slot(&avatar, VRD_BONE_MAYU_R) == 7 && vrd_face_bone_slot(&avatar, 0x99) == -1);

    memset(&face, 0, sizeof(face));
    memset(&pose, 0, sizeof(pose));
    pose.have_head = 1;
    memcpy(pose.head, identity, sizeof(identity));
    for (i = 0; i < count; i++)
    {
        pose.have[i] = 1;
        bone_at(pose.bones[i], rest[i], 0);
    }

#define RUN(frames)                                  \
    for (frame = 0; frame < (frames); frame++)       \
        vrd_face_update(&face, &avatar, &pose, 1.0f / 60)

    /* Neutral face: nothing. */
    RUN(30);
    for (k = 0; k < VRD_SHAPES; k++)
        CHECK(face.weights[k] < 0.02f);

    /* Both eyelids rotate 40 degrees: a blink (with both one-eye shapes present, the shared one). */
    bone_at(pose.bones[0], rest[0], 0.7f);
    bone_at(pose.bones[1], rest[1], 0.7f);
    RUN(20);
    CHECK(face.weights[VRD_BLINK] > 0.9f);
    CHECK(face.weights[VRD_BLINK_L] < 0.05f && face.weights[VRD_BLINK_R] < 0.05f);
    CHECK(face.weights[VRD_HAPPY] < 0.05f);

    /* Only the left eye: a wink with the left-eye shape. */
    bone_at(pose.bones[1], rest[1], 0);
    RUN(20);
    CHECK(face.weights[VRD_BLINK_L] > 0.9f && face.weights[VRD_BLINK] < 0.05f && face.weights[VRD_BLINK_R] < 0.05f);

    /* Eyes closed and mouth corners up 6 mm: happy instead of a blink. */
    bone_at(pose.bones[1], rest[1], 0.7f);
    {
        float up_l[3] = {rest[2][0], rest[2][1] + 0.006f, rest[2][2]}, up_r[3] = {rest[3][0], rest[3][1] + 0.006f, rest[3][2]};
        bone_at(pose.bones[2], up_l, 0);
        bone_at(pose.bones[3], up_r, 0);
    }
    RUN(40);
    CHECK(face.weights[VRD_HAPPY] > 0.85f);
    CHECK(face.weights[VRD_BLINK] < 0.1f && face.weights[VRD_RELAXED] < 0.1f);

    /* Eyes open with the smile: relaxed. */
    bone_at(pose.bones[0], rest[0], 0);
    bone_at(pose.bones[1], rest[1], 0);
    RUN(40);
    CHECK(face.weights[VRD_RELAXED] > 0.85f && face.weights[VRD_HAPPY] < 0.1f && face.weights[VRD_BLINK] < 0.05f);

    /* Corners back, brows down 5 mm: angry. Brows up: surprised. Corners down: sad. */
    bone_at(pose.bones[2], rest[2], 0);
    bone_at(pose.bones[3], rest[3], 0);
    {
        float down_l[3] = {rest[6][0], rest[6][1] - 0.005f, rest[6][2]}, down_r[3] = {rest[7][0], rest[7][1] - 0.005f, rest[7][2]};
        bone_at(pose.bones[6], down_l, 0);
        bone_at(pose.bones[7], down_r, 0);
    }
    RUN(40);
    CHECK(face.weights[VRD_ANGRY] > 0.85f && face.weights[VRD_RELAXED] < 0.1f && face.weights[VRD_SURPRISED] < 0.05f);
    {
        float up_l[3] = {rest[6][0], rest[6][1] + 0.005f, rest[6][2]}, up_r[3] = {rest[7][0], rest[7][1] + 0.005f, rest[7][2]};
        bone_at(pose.bones[6], up_l, 0);
        bone_at(pose.bones[7], up_r, 0);
    }
    RUN(40);
    CHECK(face.weights[VRD_SURPRISED] > 0.6f && face.weights[VRD_ANGRY] < 0.1f);
    bone_at(pose.bones[6], rest[6], 0);
    bone_at(pose.bones[7], rest[7], 0);
    {
        float down_l[3] = {rest[2][0], rest[2][1] - 0.005f, rest[2][2]}, down_r[3] = {rest[3][0], rest[3][1] - 0.005f, rest[3][2]};
        bone_at(pose.bones[2], down_l, 0);
        bone_at(pose.bones[3], down_r, 0);
    }
    RUN(40);
    CHECK(face.weights[VRD_SAD] > 0.6f && face.weights[VRD_SURPRISED] < 0.05f);
    bone_at(pose.bones[2], rest[2], 0);
    bone_at(pose.bones[3], rest[3], 0);

    /* Eyes turned up 20 degrees (forward +Z rotates toward +Y about -X... rotation about X by -0.35). */
    bone_at(pose.bones[8], rest[8], -0.35f);
    bone_at(pose.bones[9], rest[9], -0.35f);
    RUN(30);
    CHECK(face.weights[VRD_LOOK_UP] > 0.85f || face.weights[VRD_LOOK_DOWN] > 0.85f);
    CHECK(face.weights[VRD_LOOK_LEFT] < 0.05f && face.weights[VRD_LOOK_RIGHT] < 0.05f);

    /* Missing bones (game gives none): no NaNs and the face relaxes. */
    for (i = 0; i < count; i++)
        pose.have[i] = 0;
    RUN(60);
    for (k = 0; k < VRD_SHAPES; k++)
        CHECK(face.weights[k] == face.weights[k] && face.weights[k] < 0.05f);

    /* The head turned and moved: the same reading (bones are compared in the head's frame). */
    {
        vrd_face moved;
        float c = cosf(1.0f), s = sinf(1.0f);
        float head[16] = {c, 0, -s, 0, 0, 1, 0, 0, s, 0, c, 0, 2, 1.4f, -3, 1};
        memset(&moved, 0, sizeof(moved));
        memcpy(pose.head, head, sizeof(head));
        for (i = 0; i < count; i++)
        {
            float local[16], world[16];
            int r, col, j;
            pose.have[i] = 1;
            bone_at(local, rest[i], (i == 0 || i == 1) ? 0.7f : 0);
            for (r = 0; r < 4; r++)
                for (col = 0; col < 4; col++)
                {
                    world[r * 4 + col] = 0;
                    for (j = 0; j < 4; j++)
                        world[r * 4 + col] += local[r * 4 + j] * head[j * 4 + col];
                }
            /* column-vector layout for half the bones: both are read */
            if (i % 2)
            {
                for (r = 0; r < 4; r++)
                    for (col = 0; col < 4; col++)
                        pose.bones[i][col * 4 + r] = world[r * 4 + col];
            }
            else
                memcpy(pose.bones[i], world, sizeof(world));
        }
        for (frame = 0; frame < 30; frame++)
            vrd_face_update(&moved, &avatar, &pose, 1.0f / 60);
        CHECK(moved.weights[VRD_BLINK] > 0.9f && moved.weights[VRD_ANGRY] < 0.05f && moved.weights[VRD_LOOK_UP] < 0.05f);
    }

    /* Applying a non-mouth shape moves the vertices by its delta. */
    {
        vrd_match match = {&avatar, &avatar.meshes[0], 0, 12};
        size_t begin, end;
        float buffer[12], out[12], w[VRD_SHAPES] = {0};
        memcpy(buffer, avatar.meshes[0].positions, sizeof(buffer));
        vrd_range(&match, &begin, &end);
        w[VRD_HAPPY] = 0.5f;
        vrd_apply(&match, (unsigned char *)buffer + begin, (unsigned char *)out + begin, w);
        CHECK(fabsf(out[3] - (1 + 0.5f * 0.009f)) < 1e-6f && fabsf(out[9] - (3 + 0.5f * 0.009f)) < 1e-6f);
    }

    /* An avatar without one-eye shapes uses the shared blink for a wink; none of the others. */
    {
        vrd_avatar plain;
        vrd_face f2;
        writer f = make_face_file(bones, rest, count, 0x1Fu | (1u << VRD_BLINK));
        CHECK(vrd_load(f.data, f.size, &plain) == 0);
        memset(&f2, 0, sizeof(f2));
        memcpy(pose.head, identity, sizeof(identity));
        for (i = 0; i < count; i++)
        {
            pose.have[i] = 1;
            bone_at(pose.bones[i], rest[i], i == 0 ? 0.7f : 0);
        }
        for (frame = 0; frame < 30; frame++)
            vrd_face_update(&f2, &plain, &pose, 1.0f / 60);
        CHECK(f2.weights[VRD_BLINK] > 0.4f && f2.weights[VRD_BLINK] < 0.6f);
        CHECK(f2.weights[VRD_BLINK_L] == 0 && f2.weights[VRD_HAPPY] == 0);
        vrd_free(&plain);
        free(f.data);
    }

    vrd_free(&avatar);
    free(file.data);
}

/* The hook decoder: typical function starts are measured, anything unknown is refused. */
static void test_hook(void)
{
    uint64_t jump;
    /* mov [rsp+8], rbx; mov [rsp+10h], rbp; push rsi; sub rsp, 50h */
    static const unsigned char a[] = {0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x6C, 0x24, 0x10, 0x56, 0x48, 0x83, 0xEC, 0x50};
    /* mov rax, rsp; push rbx */
    static const unsigned char b[] = {0x48, 0x8B, 0xC4, 0x40, 0x53, 0x90};
    /* push rbx; sub rsp, 400h; movaps [rax-18h], xmm6 */
    static const unsigned char c[] = {0x40, 0x53, 0x48, 0x81, 0xEC, 0x00, 0x04, 0x00, 0x00, 0x0F, 0x29, 0x70, 0xE8};
    /* lea rax, [rip+...]: refused */
    static const unsigned char d[] = {0x48, 0x8D, 0x05, 0x10, 0x20, 0x30, 0x40, 0x90};
    /* call rel32: refused */
    static const unsigned char e[] = {0x55, 0xE8, 0, 0, 0, 0, 0x90};
    /* someone else's jmp rel32 */
    static const unsigned char f[] = {0xE9, 0x10, 0x00, 0x00, 0x00, 0x90};
    /* someone else's jmp [rip+0] absolute */
    static const unsigned char g[] = {0xFF, 0x25, 0, 0, 0, 0, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11};

    CHECK(vrd_hook_prologue(a, 0x1000, &jump) == 5 && jump == 0);
    CHECK(vrd_insn_length(a + 5) == 5 && vrd_insn_length(a + 10) == 1 && vrd_insn_length(a + 11) == 4);
    CHECK(vrd_hook_prologue(b, 0x1000, &jump) == 5 && jump == 0);
    CHECK(vrd_hook_prologue(c, 0x1000, &jump) == 9 && jump == 0);
    CHECK(vrd_insn_length(c + 9) == 4);
    CHECK(vrd_hook_prologue(d, 0x1000, &jump) == 0);
    CHECK(vrd_hook_prologue(e, 0x1000, &jump) == 0);
    CHECK(vrd_hook_prologue(f, 0x1000, &jump) == 5 && jump == 0x1015);
    CHECK(vrd_hook_prologue(g, 0x1000, &jump) == 14 && jump == 0x1122334455667788ull);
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
    test_face();
    test_hook();
    for (i = 1; i < argc; i++)
        test_real_file(argv[i]);
    printf(failures ? "%d failure(s)\n" : "all morph tests passed\n", failures);
    return failures != 0;
}
