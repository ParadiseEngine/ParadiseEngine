// Writes the fixtures of MikkTSpaceTests: meshes and the tangents the reference mikktspace.c gives them.
//
//   cc -O2 -ffp-contract=off -o reference reference.c mikktspace.c -lm && ./reference <directory>
//
// with mikktspace.c and mikktspace.h from https://github.com/mmikk/MikkTSpace beside it (the fixtures here are of
// commit 3e895b49d05ea07e4c2133156cfa94369e19e409, gcc on x86-64 Linux). -ffp-contract=off keeps the compiler from
// fusing a multiply and an add, which the port does not do either. A fixture is text: the
// vertices (position, normal, texture coordinate), the triangle indices, then the tangent and sign of each
// corner, floats as the hexadecimal of their bits.

#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "mikktspace.h"

typedef struct
{
    float *vertices; // 8 a vertex
    int vertexCount;
    int *indices;
    int indexCount;
    float *tangents; // 4 a corner
} Mesh;

static int vertex(Mesh *m, float px, float py, float pz, float nx, float ny, float nz, float u, float v)
{
    float *at;
    m->vertices = realloc(m->vertices, sizeof(float) * 8 * (m->vertexCount + 1));
    at = m->vertices + 8 * m->vertexCount;
    at[0] = px; at[1] = py; at[2] = pz; at[3] = nx; at[4] = ny; at[5] = nz; at[6] = u; at[7] = v;
    return m->vertexCount++;
}

static void triangle(Mesh *m, int a, int b, int c)
{
    m->indices = realloc(m->indices, sizeof(int) * (m->indexCount + 3));
    m->indices[m->indexCount++] = a;
    m->indices[m->indexCount++] = b;
    m->indices[m->indexCount++] = c;
}

static int faces(const SMikkTSpaceContext *c) { return ((Mesh *)c->m_pUserData)->indexCount / 3; }
static int faceVertices(const SMikkTSpaceContext *c, const int f) { (void)c; (void)f; return 3; }
static const float *corner(const SMikkTSpaceContext *c, int f, int v)
{
    Mesh *m = (Mesh *)c->m_pUserData;
    return m->vertices + 8 * m->indices[f * 3 + v];
}
static void position(const SMikkTSpaceContext *c, float out[], const int f, const int v) { memcpy(out, corner(c, f, v), 12); }
static void normal(const SMikkTSpaceContext *c, float out[], const int f, const int v) { memcpy(out, corner(c, f, v) + 3, 12); }
static void texCoord(const SMikkTSpaceContext *c, float out[], const int f, const int v) { memcpy(out, corner(c, f, v) + 6, 8); }
static void setTangent(const SMikkTSpaceContext *c, const float t[], const float sign, const int f, const int v)
{
    float *at = ((Mesh *)c->m_pUserData)->tangents + 4 * (f * 3 + v);
    at[0] = t[0]; at[1] = t[1]; at[2] = t[2]; at[3] = sign;
}

static void hex(FILE *file, const float *values, int count)
{
    int i;
    for (i = 0; i < count; i++)
    {
        uint32_t bits;
        memcpy(&bits, values + i, 4);
        fprintf(file, i + 1 < count ? "%08x " : "%08x\n", bits);
    }
}

static void write(Mesh *m, const char *directory, const char *name)
{
    SMikkTSpaceInterface interface;
    SMikkTSpaceContext context;
    char path[1024];
    FILE *file;
    int i;

    memset(&interface, 0, sizeof(interface));
    interface.m_getNumFaces = faces;
    interface.m_getNumVerticesOfFace = faceVertices;
    interface.m_getPosition = position;
    interface.m_getNormal = normal;
    interface.m_getTexCoord = texCoord;
    interface.m_setTSpaceBasic = setTangent;
    context.m_pInterface = &interface;
    context.m_pUserData = m;
    m->tangents = calloc(m->indexCount * 4, sizeof(float));
    if (!genTangSpaceDefault(&context))
    {
        fprintf(stderr, "%s: genTangSpaceDefault failed\n", name);
        exit(1);
    }

    snprintf(path, sizeof(path), "%s/%s.txt", directory, name);
    file = fopen(path, "w");
    fprintf(file, "vertices %d\n", m->vertexCount);
    for (i = 0; i < m->vertexCount; i++) hex(file, m->vertices + 8 * i, 8);
    fprintf(file, "indices %d\n", m->indexCount);
    for (i = 0; i < m->indexCount; i += 3) fprintf(file, "%d %d %d\n", m->indices[i], m->indices[i + 1], m->indices[i + 2]);
    fprintf(file, "tangents %d\n", m->indexCount);
    for (i = 0; i < m->indexCount; i++) hex(file, m->tangents + 4 * i, 4);
    fclose(file);
    printf("%s: %d vertices, %d triangles\n", name, m->vertexCount, m->indexCount / 3);
}

// A unit quad in the XY plane facing +Z, its texture upright as glTF has it: V runs down the image, so down -Y.
static void quad(Mesh *m)
{
    int a = vertex(m, 0, 0, 0, 0, 0, 1, 0, 1);
    int b = vertex(m, 1, 0, 0, 0, 0, 1, 1, 1);
    int c = vertex(m, 1, 1, 0, 0, 0, 1, 1, 0);
    int d = vertex(m, 0, 1, 0, 0, 0, 1, 0, 0);
    triangle(m, a, b, c);
    triangle(m, a, c, d);
}

// A UV sphere whose first and last column share positions and normals and differ in U, and whose poles have a
// vertex per segment.
static void sphere(Mesh *m, int segments, int rings)
{
    const float pi = 3.14159265358979f;
    int r, s;
    for (r = 0; r <= rings; r++)
    {
        for (s = 0; s <= segments; s++)
        {
            float u = (float)s / segments;
            float v = (float)r / rings;
            float phi = (s == segments ? 0.0f : u) * 2 * pi;
            float theta = v * pi;
            float x = sinf(theta) * cosf(phi);
            float y = cosf(theta);
            float z = -sinf(theta) * sinf(phi);
            if (r == 0) { x = 0; y = 1; z = 0; u = ((float)s + 0.5f) / segments; }
            if (r == rings) { x = 0; y = -1; z = 0; u = ((float)s + 0.5f) / segments; }
            vertex(m, x, y, z, x, y, z, u, v);
        }
    }

    for (r = 0; r < rings; r++)
    {
        for (s = 0; s < segments; s++)
        {
            int a = r * (segments + 1) + s;
            int b = a + segments + 1;
            if (r != 0) triangle(m, a, b, a + 1);
            if (r != rings - 1) triangle(m, a + 1, b, b + 1);
        }
    }
}

// Two quads in the XZ plane facing +Y that share the edge at x = 0, where the texture is mirrored: U is |x|.
static void mirrored(Mesh *m)
{
    int left0 = vertex(m, -1, 0, 0, 0, 1, 0, 1, 0);
    int left1 = vertex(m, -1, 0, 1, 0, 1, 0, 1, 1);
    int mid0 = vertex(m, 0, 0, 0, 0, 1, 0, 0, 0);
    int mid1 = vertex(m, 0, 0, 1, 0, 1, 0, 0, 1);
    int right0 = vertex(m, 1, 0, 0, 0, 1, 0, 1, 0);
    int right1 = vertex(m, 1, 0, 1, 0, 1, 0, 1, 1);
    triangle(m, left0, left1, mid1);
    triangle(m, left0, mid1, mid0);
    triangle(m, mid0, mid1, right1);
    triangle(m, mid0, right1, right0);
}

// A quad whose U runs along +Y and V along +X, so that its tangents are not the ones a corner without any holds,
// and around it: a triangle that repeats a position, one with no area in the texture, and one that repeats a
// position and touches nothing else.
static void degenerate(Mesh *m)
{
    int e, f, g, h, i, j;
    int a = vertex(m, 0, 0, 0, 0, 0, 1, 0, 0);
    int b = vertex(m, 1, 0, 0, 0, 0, 1, 0, 1);
    int c = vertex(m, 1, 1, 0, 0, 0, 1, 1, 1);
    int d = vertex(m, 0, 1, 0, 0, 0, 1, 1, 0);
    triangle(m, a, b, c);
    triangle(m, a, c, d);
    e = vertex(m, 1, 0, 0, 0, 0, 1, 0, 1); // vertex 1 again, as another vertex
    f = vertex(m, 2, 0, 0, 0, 0, 1, 0, 2);
    triangle(m, b, e, f);
    g = vertex(m, 0, 2, 0, 0, 0, 1, 1, 0); // above vertex 3, at its texture coordinate
    triangle(m, d, c, g);
    h = vertex(m, 5, 5, 0, 0, 0, 1, 0.25f, 0.25f);
    i = vertex(m, 5, 5, 0, 0, 0, 1, 0.5f, 0.25f);
    j = vertex(m, 6, 5, 0, 0, 0, 1, 0.5f, 0.5f);
    triangle(m, h, i, j);
}

static uint32_t s_random = 12345;
static float random01(void)
{
    s_random = s_random * 1664525u + 1013904223u;
    return (float)(s_random >> 8) / 16777216.0f;
}

// Triangles over few distinct positions, normals and texture coordinates, so that corners weld, edges are shared
// by many triangles, orientations mix and some triangles are degenerate. Too large to keep as a fixture.
static void soup(Mesh *m, int vertices, int triangles, int grid)
{
    int i;
    for (i = 0; i < vertices; i++)
    {
        float px = floorf(random01() * grid), py = floorf(random01() * grid), pz = floorf(random01() * 3);
        float nx = floorf(random01() * 3) - 1, ny = floorf(random01() * 3) - 1, nz = 1;
        float length = sqrtf(nx * nx + ny * ny + nz * nz);
        float u = floorf(random01() * 4) / 4, v = floorf(random01() * 4) / 4;
        vertex(m, px, py, pz, nx / length, ny / length, nz / length, u, v);
    }

    for (i = 0; i < triangles; i++)
    {
        int a = (int)(random01() * vertices);
        int b = (a + 1 + (int)(random01() * 12)) % vertices;
        int c = (a + 1 + (int)(random01() * 12)) % vertices;
        triangle(m, a, b, c);
    }
}

int main(int argc, char **argv)
{
    const char *directory = argc > 1 ? argv[1] : ".";
    Mesh m;

    memset(&m, 0, sizeof(m)); quad(&m); write(&m, directory, "quad");
    memset(&m, 0, sizeof(m)); sphere(&m, 12, 6); write(&m, directory, "sphere");
    memset(&m, 0, sizeof(m)); mirrored(&m); write(&m, directory, "mirrored");
    memset(&m, 0, sizeof(m)); degenerate(&m); write(&m, directory, "degenerate");
    if (argc > 2)
    {
        memset(&m, 0, sizeof(m)); sphere(&m, 256, 128); write(&m, directory, "large-sphere");
        memset(&m, 0, sizeof(m)); soup(&m, 3000, 20000, 12); write(&m, directory, "soup");
        memset(&m, 0, sizeof(m)); soup(&m, 200, 3000, 3); write(&m, directory, "dense-soup");
    }

    return 0;
}
