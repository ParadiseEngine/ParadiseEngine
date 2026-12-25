// A C# port of mikktspace.c (https://github.com/mmikk/MikkTSpace), which carries this notice:
//
//   Copyright (C) 2011 by Morten S. Mikkelsen
//
//   This software is provided 'as-is', without any express or implied
//   warranty.  In no event will the authors be held liable for any damages
//   arising from the use of this software.
//
//   Permission is granted to anyone to use this software for any purpose,
//   including commercial applications, and to alter it and redistribute it
//   freely, subject to the following restrictions:
//
//   1. The origin of this software must not be misrepresented; you must not
//      claim that you wrote the original software. If you use this software
//      in a product, an acknowledgment in the product documentation would be
//      appreciated but is not required.
//   2. Altered source versions must be plainly marked as such, and must not be
//      misrepresented as being the original software.
//   3. This notice may not be removed or altered from any source distribution.
//
// This is an altered version, not the original software. It is translated to C#, takes indexed
// triangles only (the quad paths are gone), returns the tangent and its orientation without the
// bitangent and the magnitudes, says which corners it derived a tangent for, walks a vertex's
// triangles and sorts with a bounded stack, projects a triangle's derivatives once a group, and
// finds a degenerate triangle's tangents through a table instead of a search. The arithmetic that
// reaches a tangent, and its order, are the original's.

using System.Numerics;

namespace Paradise.Assets.Gltf;

/// <summary>Mikkelsen's tangent space for a triangle list, as glTF asks for where a mesh has no tangents.</summary>
/// <remarks>
/// The tangents are per corner. Corners of one vertex that lie across a texture seam or a mirror of
/// the texture coordinates get different ones, so the caller splits such a vertex.
/// </remarks>
internal sealed class MikkTSpace
{
    private const int MarkDegenerate = 1;
    private const int GroupWithAny = 4;
    private const int OrientPreserving = 8;
    private const uint SortSeed = 39871946;
    private const int Cells = 2048;
    private const float MinNormal = 1.17549435e-38f;

    private readonly float[] _vertices;
    private readonly uint[] _indices;
    private readonly int _totalTriangles;
    private int _triangles;

    // The welded corner each triangle corner stands for; a corner is face * 3 + vertex of the input.
    private readonly int[] _triList;
    private readonly int[] _flags;
    private readonly int[] _orgFace;
    private readonly int[] _neighbors;
    private readonly int[] _assignedGroup;
    private readonly Vector3[] _os;
    private readonly Vector3[] _ot;

    private int[] _groupFaceCount = [];
    private int[] _groupFaceOffset = [];
    private int[] _groupVertex = [];
    private bool[] _groupOrient = [];
    private int[] _groupTriangles = [];
    private readonly Stack<int> _pending = new();

    private readonly Vector3[] _tangents;
    private readonly bool[] _orients;
    private readonly bool[] _derived;

    private MikkTSpace(float[] vertices, uint[] indices, int triangles)
    {
        _vertices = vertices;
        _indices = indices;
        _totalTriangles = triangles;
        _triList = new int[triangles * 3];
        _flags = new int[triangles];
        _orgFace = new int[triangles];
        _neighbors = new int[triangles * 3];
        _assignedGroup = new int[triangles * 3];
        _os = new Vector3[triangles];
        _ot = new Vector3[triangles];
        _tangents = new Vector3[triangles * 3];
        _orients = new bool[triangles * 3];
        _derived = new bool[triangles * 3];
    }

    /// <summary>The tangent of each corner of the first <c>indices.Length / 3</c> triangles, over vertices in <see cref="GltfPrimitive"/>'s layout.</summary>
    /// <param name="tangents">Per corner, the unit tangent and in W the reference's sign, which is +1 where the bitangent is <c>cross(normal, tangent)</c> along increasing V.</param>
    /// <param name="derived">Per corner, whether the tangent comes from a triangle with area in space and in the texture; the others hold (1, 0, 0, −1).</param>
    public static void Generate(float[] vertices, uint[] indices, out Vector4[] tangents, out bool[] derived)
    {
        var triangles = indices.Length / 3;
        var generator = new MikkTSpace(vertices, indices, triangles);
        if (triangles > 0) generator.Run();

        tangents = new Vector4[triangles * 3];
        for (var corner = 0; corner < tangents.Length; corner++)
        {
            tangents[corner] = new Vector4(generator._tangents[corner], generator._orients[corner] ? 1f : -1f);
        }

        derived = generator._derived;
    }

    private void Run()
    {
        for (var corner = 0; corner < _triList.Length; corner++) _triList[corner] = corner;
        for (var t = 0; t < _totalTriangles; t++) _orgFace[t] = t;

        WeldCorners();

        var degenerate = 0;
        for (var t = 0; t < _totalTriangles; t++)
        {
            var p0 = Position(_triList[t * 3]);
            var p1 = Position(_triList[t * 3 + 1]);
            var p2 = Position(_triList[t * 3 + 2]);
            if (p0 == p1 || p0 == p2 || p1 == p2)
            {
                _flags[t] |= MarkDegenerate;
                degenerate++;
            }
        }

        _triangles = _totalTriangles - degenerate;
        MoveDegenerateTrianglesLast();
        InitTriangles();
        var groups = BuildGroups();

        for (var corner = 0; corner < _tangents.Length; corner++) _tangents[corner] = Vector3.UnitX;

        var thresholdCos = (float)Math.Cos(180.0f * MathF.PI / 180.0f);
        GenerateTangents(groups, thresholdCos);
        CopyToDegenerateTriangles();
    }

    private Vector3 Position(int corner)
    {
        var at = (int)_indices[corner] * GltfPrimitive.FloatsPerVertex;
        return new Vector3(_vertices[at], _vertices[at + 1], _vertices[at + 2]);
    }

    private Vector3 Normal(int corner)
    {
        var at = (int)_indices[corner] * GltfPrimitive.FloatsPerVertex;
        return new Vector3(_vertices[at + 3], _vertices[at + 4], _vertices[at + 5]);
    }

    private Vector2 TexCoord(int corner)
    {
        var at = (int)_indices[corner] * GltfPrimitive.FloatsPerVertex;
        return new Vector2(_vertices[at + 6], _vertices[at + 7]);
    }

    // Vector3.Dot may sum in another order than the reference, which would round differently.
    private static float Dot(Vector3 a, Vector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static float Length(Vector3 v) => MathF.Sqrt(Dot(v, v));

    private static Vector3 Normalize(Vector3 v) => (1 / Length(v)) * v;

    private static bool NotZero(float x) => MathF.Abs(x) > MinNormal;

    private static bool NotZero(Vector3 v) => NotZero(v.X) || NotZero(v.Y) || NotZero(v.Z);

    private static Vector3 ProjectAndNormalize(Vector3 v, Vector3 normal)
    {
        var projected = v - Dot(normal, v) * normal;
        return NotZero(projected) ? Normalize(projected) : projected;
    }

    // welding

    private struct TmpVert
    {
        public Vector3 Vert;
        public int Index;
    }

    private static int FindGridCell(float min, float max, float value)
    {
        var index = (int)(Cells * ((value - min) / (max - min)));
        return index < Cells ? (index >= 0 ? index : 0) : (Cells - 1);
    }

    private void WeldCorners()
    {
        var corners = _totalTriangles * 3;
        var min = Position(0);
        var max = min;
        for (var i = 1; i < corners; i++)
        {
            var p = Position(_triList[i]);
            if (min.X > p.X) min.X = p.X;
            else if (max.X < p.X) max.X = p.X;
            if (min.Y > p.Y) min.Y = p.Y;
            else if (max.Y < p.Y) max.Y = p.Y;
            if (min.Z > p.Z) min.Z = p.Z;
            else if (max.Z < p.Z) max.Z = p.Z;
        }

        var dim = max - min;
        var channel = 0;
        if (dim.Y > dim.X && dim.Y > dim.Z) channel = 1;
        else if (dim.Z > dim.X) channel = 2;
        var lowest = min[channel];
        var highest = max[channel];

        var hashTable = new int[corners];
        var hashCount = new int[Cells];
        var hashOffsets = new int[Cells];
        var hashCount2 = new int[Cells];

        for (var i = 0; i < corners; i++)
        {
            hashCount[FindGridCell(lowest, highest, Position(_triList[i])[channel])]++;
        }

        for (var k = 1; k < Cells; k++) hashOffsets[k] = hashOffsets[k - 1] + hashCount[k - 1];

        for (var i = 0; i < corners; i++)
        {
            var cell = FindGridCell(lowest, highest, Position(_triList[i])[channel]);
            hashTable[hashOffsets[cell] + hashCount2[cell]] = i;
            hashCount2[cell]++;
        }

        var maxCount = hashCount[0];
        for (var k = 1; k < Cells; k++)
        {
            if (maxCount < hashCount[k]) maxCount = hashCount[k];
        }

        var tmp = new TmpVert[maxCount];
        for (var k = 0; k < Cells; k++)
        {
            var entries = hashCount[k];
            if (entries < 2) continue;

            for (var e = 0; e < entries; e++)
            {
                var i = hashTable[hashOffsets[k] + e];
                tmp[e].Vert = Position(_triList[i]);
                tmp[e].Index = i;
            }

            MergeVerts(tmp, 0, entries - 1);
        }
    }

    private void MergeVerts(TmpVert[] tmp, int left, int right)
    {
        var min = tmp[left].Vert;
        var max = min;
        for (var l = left + 1; l <= right; l++)
        {
            for (var c = 0; c < 3; c++)
            {
                if (min[c] > tmp[l].Vert[c]) min[c] = tmp[l].Vert[c];
                if (max[c] < tmp[l].Vert[c]) max[c] = tmp[l].Vert[c];
            }
        }

        var dx = max.X - min.X;
        var dy = max.Y - min.Y;
        var dz = max.Z - min.Z;

        var channel = 0;
        if (dy > dx && dy > dz) channel = 1;
        else if (dz > dx) channel = 2;

        var separator = 0.5f * (max[channel] + min[channel]);
        if (!float.IsFinite(separator)) return;

        // The separator is no longer strictly between the extremes: every vertex here is at one place.
        if (separator >= max[channel] || separator <= min[channel])
        {
            for (var l = left; l <= right; l++)
            {
                var i = tmp[l].Index;
                var index = _triList[i];
                var p = Position(index);
                var n = Normal(index);
                var t = TexCoord(index);

                for (var l2 = left; l2 < l; l2++)
                {
                    var i2 = tmp[l2].Index;
                    var index2 = _triList[i2];
                    if (p == Position(index2) && n == Normal(index2) && t == TexCoord(index2))
                    {
                        _triList[i] = _triList[i2];
                        break;
                    }
                }
            }

            return;
        }

        var iL = left;
        var iR = right;
        while (iL < iR)
        {
            var readyLeftSwap = false;
            var readyRightSwap = false;
            while (!readyLeftSwap && iL < iR)
            {
                readyLeftSwap = !(tmp[iL].Vert[channel] < separator);
                if (!readyLeftSwap) ++iL;
            }

            while (!readyRightSwap && iL < iR)
            {
                readyRightSwap = tmp[iR].Vert[channel] < separator;
                if (!readyRightSwap) --iR;
            }

            if (readyLeftSwap && readyRightSwap)
            {
                (tmp[iL], tmp[iR]) = (tmp[iR], tmp[iL]);
                ++iL;
                --iR;
            }
        }

        if (iL == iR)
        {
            if (tmp[iR].Vert[channel] < separator) ++iL;
            else --iR;
        }

        if (left < iR) MergeVerts(tmp, left, iR);
        if (iL < right) MergeVerts(tmp, iL, right);
    }

    // degenerate triangles

    private void MoveDegenerateTrianglesLast()
    {
        var nextGood = 1;
        var t = 0;
        var stillFindingGoodOnes = true;
        while (t < _triangles && stillFindingGoodOnes)
        {
            if ((_flags[t] & MarkDegenerate) == 0)
            {
                if (nextGood < t + 2) nextGood = t + 2;
            }
            else
            {
                var justADegenerate = true;
                while (justADegenerate && nextGood < _totalTriangles)
                {
                    if ((_flags[nextGood] & MarkDegenerate) == 0) justADegenerate = false;
                    else ++nextGood;
                }

                var t0 = t;
                var t1 = nextGood;
                ++nextGood;

                if (!justADegenerate)
                {
                    for (var i = 0; i < 3; i++)
                    {
                        (_triList[t0 * 3 + i], _triList[t1 * 3 + i]) = (_triList[t1 * 3 + i], _triList[t0 * 3 + i]);
                    }

                    (_flags[t0], _flags[t1]) = (_flags[t1], _flags[t0]);
                    (_orgFace[t0], _orgFace[t1]) = (_orgFace[t1], _orgFace[t0]);
                }
                else
                {
                    stillFindingGoodOnes = false;
                }
            }

            if (stillFindingGoodOnes) ++t;
        }
    }

    private void CopyToDegenerateTriangles()
    {
        if (_triangles == _totalTriangles) return;

        // The first corner of a good triangle that stands for each welded corner, what the reference searches for.
        var firstGoodCorner = new int[_totalTriangles * 3];
        Array.Fill(firstGoodCorner, -1);
        for (var j = _triangles * 3 - 1; j >= 0; j--) firstGoodCorner[_triList[j]] = j;

        for (var t = _triangles; t < _totalTriangles; t++)
        {
            for (var i = 0; i < 3; i++)
            {
                var j = firstGoodCorner[_triList[t * 3 + i]];
                if (j < 0) continue;

                var source = _orgFace[j / 3] * 3 + j % 3;
                var destination = _orgFace[t] * 3 + i;
                _tangents[destination] = _tangents[source];
                _orients[destination] = _orients[source];
                _derived[destination] = _derived[source];
            }
        }
    }

    // triangle derivatives and neighbours

    private void InitTriangles()
    {
        for (var f = 0; f < _triangles; f++)
        {
            for (var i = 0; i < 3; i++)
            {
                _neighbors[f * 3 + i] = -1;
                _assignedGroup[f * 3 + i] = -1;
            }

            _flags[f] |= GroupWithAny;
        }

        for (var f = 0; f < _triangles; f++)
        {
            var v1 = Position(_triList[f * 3]);
            var v2 = Position(_triList[f * 3 + 1]);
            var v3 = Position(_triList[f * 3 + 2]);
            var t1 = TexCoord(_triList[f * 3]);
            var t2 = TexCoord(_triList[f * 3 + 1]);
            var t3 = TexCoord(_triList[f * 3 + 2]);

            var t21x = t2.X - t1.X;
            var t21y = t2.Y - t1.Y;
            var t31x = t3.X - t1.X;
            var t31y = t3.Y - t1.Y;
            var d1 = v2 - v1;
            var d2 = v3 - v1;

            var signedAreaSTx2 = t21x * t31y - t21y * t31x;
            var vOs = t31y * d1 - t21y * d2;
            var vOt = -t31x * d1 + t21x * d2;

            _flags[f] |= signedAreaSTx2 > 0 ? OrientPreserving : 0;

            if (NotZero(signedAreaSTx2))
            {
                var absArea = MathF.Abs(signedAreaSTx2);
                var lenOs = Length(vOs);
                var lenOt = Length(vOt);
                var s = (_flags[f] & OrientPreserving) == 0 ? -1.0f : 1.0f;
                if (NotZero(lenOs)) _os[f] = (s / lenOs) * vOs;
                if (NotZero(lenOt)) _ot[f] = (s / lenOt) * vOt;

                var magS = lenOs / absArea;
                var magT = lenOt / absArea;
                if (NotZero(magS) && NotZero(magT)) _flags[f] &= ~GroupWithAny;
            }
        }

        BuildNeighbors();
    }

    private struct Edge
    {
        public int I0;
        public int I1;
        public int F;

        public readonly int Key(int channel) => channel == 0 ? I0 : channel == 1 ? I1 : F;
    }

    private void BuildNeighbors()
    {
        var entries = _triangles * 3;
        var edges = new Edge[entries];
        for (var f = 0; f < _triangles; f++)
        {
            for (var i = 0; i < 3; i++)
            {
                var i0 = _triList[f * 3 + i];
                var i1 = _triList[f * 3 + (i < 2 ? i + 1 : 0)];
                edges[f * 3 + i] = new Edge { I0 = i0 < i1 ? i0 : i1, I1 = !(i0 < i1) ? i0 : i1, F = f };
            }
        }

        SortEdges(edges, 0, entries - 1, 0, SortSeed);

        // As in the reference, the last run of each of these two passes is left as the pass before sorted it.
        var start = 0;
        for (var i = 1; i < entries; i++)
        {
            if (edges[start].I0 != edges[i].I0)
            {
                var left = start;
                start = i;
                SortEdges(edges, left, i - 1, 1, SortSeed);
            }
        }

        start = 0;
        for (var i = 1; i < entries; i++)
        {
            if (edges[start].I0 != edges[i].I0 || edges[start].I1 != edges[i].I1)
            {
                var left = start;
                start = i;
                SortEdges(edges, left, i - 1, 2, SortSeed);
            }
        }

        for (var i = 0; i < entries; i++)
        {
            var i0 = edges[i].I0;
            var i1 = edges[i].I1;
            var f = edges[i].F;

            GetEdge(out var i0A, out var i1A, out var edgeA, f, i0, i1);
            if (_neighbors[f * 3 + edgeA] != -1) continue;

            var j = i + 1;
            var edgeB = 0;
            var found = false;
            while (j < entries && i0 == edges[j].I0 && i1 == edges[j].I1 && !found)
            {
                var t = edges[j].F;
                GetEdge(out var i1B, out var i0B, out edgeB, t, edges[j].I0, edges[j].I1);
                if (i0A == i0B && i1A == i1B && _neighbors[t * 3 + edgeB] == -1) found = true;
                else ++j;
            }

            if (found)
            {
                var t = edges[j].F;
                _neighbors[f * 3 + edgeA] = t;
                _neighbors[t * 3 + edgeB] = f;
            }
        }
    }

    private void GetEdge(out int i0, out int i1, out int edge, int triangle, int i0In, int i1In)
    {
        var a = _triList[triangle * 3];
        var b = _triList[triangle * 3 + 1];
        var c = _triList[triangle * 3 + 2];
        if (a == i0In || a == i1In)
        {
            if (b == i0In || b == i1In)
            {
                edge = 0;
                i0 = a;
                i1 = b;
            }
            else
            {
                edge = 2;
                i0 = c;
                i1 = a;
            }
        }
        else
        {
            edge = 1;
            i0 = b;
            i1 = c;
        }
    }

    private static uint NextSeed(uint seed)
    {
        var t = (int)(seed & 31);
        var rotated = (seed << t) | (seed >> (32 - t));
        return seed + rotated + 3;
    }

    // The reference recurses into both halves with the same seed. Looping over the larger half gives it that
    // seed too, and keeps the stack shallow whatever the pivots are.
    private static void SortEdges(Edge[] buffer, int left, int right, int channel, uint seed)
    {
        while (true)
        {
            var elements = right - left + 1;
            if (elements < 2) return;
            if (elements == 2)
            {
                if (buffer[left].Key(channel) > buffer[right].Key(channel))
                {
                    (buffer[left], buffer[right]) = (buffer[right], buffer[left]);
                }

                return;
            }

            seed = NextSeed(seed);

            var iL = left;
            var iR = right;
            var mid = buffer[(int)(seed % (uint)elements) + iL].Key(channel);

            do
            {
                while (buffer[iL].Key(channel) < mid) ++iL;
                while (buffer[iR].Key(channel) > mid) --iR;

                if (iL <= iR)
                {
                    (buffer[iL], buffer[iR]) = (buffer[iR], buffer[iL]);
                    ++iL;
                    --iR;
                }
            }
            while (iL <= iR);

            if (iR - left < right - iL)
            {
                if (left < iR) SortEdges(buffer, left, iR, channel, seed);
                left = iL;
            }
            else
            {
                if (iL < right) SortEdges(buffer, iL, right, channel, seed);
                right = iR;
            }
        }
    }

    private static void Sort(int[] buffer, int left, int right, uint seed)
    {
        while (left < right)
        {
            seed = NextSeed(seed);

            var iL = left;
            var iR = right;
            var mid = buffer[(int)(seed % (uint)(iR - iL + 1)) + iL];

            do
            {
                while (buffer[iL] < mid) ++iL;
                while (buffer[iR] > mid) --iR;

                if (iL <= iR)
                {
                    (buffer[iL], buffer[iR]) = (buffer[iR], buffer[iL]);
                    ++iL;
                    --iR;
                }
            }
            while (iL <= iR);

            if (iR - left < right - iL)
            {
                if (left < iR) Sort(buffer, left, iR, seed);
                left = iL;
            }
            else
            {
                if (iL < right) Sort(buffer, iL, right, seed);
                right = iR;
            }
        }
    }

    // groups: the triangles around a vertex that share its tangent space

    private int BuildGroups()
    {
        var maxGroups = _triangles * 3;
        _groupFaceCount = new int[maxGroups];
        _groupFaceOffset = new int[maxGroups];
        _groupVertex = new int[maxGroups];
        _groupOrient = new bool[maxGroups];
        _groupTriangles = new int[maxGroups];

        var groups = 0;
        var offset = 0;
        for (var f = 0; f < _triangles; f++)
        {
            for (var i = 0; i < 3; i++)
            {
                if ((_flags[f] & GroupWithAny) != 0 || _assignedGroup[f * 3 + i] != -1) continue;

                var group = groups++;
                _assignedGroup[f * 3 + i] = group;
                _groupVertex[group] = _triList[f * 3 + i];
                _groupOrient[group] = (_flags[f] & OrientPreserving) != 0;
                _groupFaceCount[group] = 0;
                _groupFaceOffset[group] = offset;
                AddTriangleToGroup(group, f);

                var neighborL = _neighbors[f * 3 + i];
                var neighborR = _neighbors[f * 3 + (i > 0 ? i - 1 : 2)];
                if (neighborL >= 0) AssignAround(neighborL, group);
                if (neighborR >= 0) AssignAround(neighborR, group);

                offset += _groupFaceCount[group];
            }
        }

        return groups;
    }

    private void AddTriangleToGroup(int group, int triangle)
    {
        _groupTriangles[_groupFaceOffset[group] + _groupFaceCount[group]] = triangle;
        _groupFaceCount[group]++;
    }

    // The reference's AssignRecur, depth first and the left neighbour before the right, on a stack of its own:
    // a vertex may have any number of triangles around it.
    private void AssignAround(int start, int group)
    {
        _pending.Push(start);
        while (_pending.Count > 0)
        {
            var triangle = _pending.Pop();
            var vertex = _groupVertex[group];
            int i;
            if (_triList[triangle * 3] == vertex) i = 0;
            else if (_triList[triangle * 3 + 1] == vertex) i = 1;
            else i = 2;

            if (_assignedGroup[triangle * 3 + i] != -1) continue;

            if ((_flags[triangle] & GroupWithAny) != 0
                && _assignedGroup[triangle * 3] == -1
                && _assignedGroup[triangle * 3 + 1] == -1
                && _assignedGroup[triangle * 3 + 2] == -1)
            {
                // The first group to take a triangle without a tangent of its own gives it its orientation.
                _flags[triangle] &= ~OrientPreserving;
                _flags[triangle] |= _groupOrient[group] ? OrientPreserving : 0;
            }

            if (((_flags[triangle] & OrientPreserving) != 0) != _groupOrient[group]) continue;

            AddTriangleToGroup(group, triangle);
            _assignedGroup[triangle * 3 + i] = group;

            var neighborL = _neighbors[triangle * 3 + i];
            var neighborR = _neighbors[triangle * 3 + (i > 0 ? i - 1 : 2)];
            if (neighborR >= 0) _pending.Push(neighborR);
            if (neighborL >= 0) _pending.Push(neighborL);
        }
    }

    // tangents

    private void GenerateTangents(int groups, float thresholdCos)
    {
        var maxFaces = 0;
        for (var g = 0; g < groups; g++)
        {
            if (maxFaces < _groupFaceCount[g]) maxFaces = _groupFaceCount[g];
        }

        if (maxFaces == 0) return;

        var subGroupTangents = new Vector3[maxFaces];
        var subGroups = new int[maxFaces][];
        var members = new int[maxFaces];
        var projectedOs = new Vector3[maxFaces];
        var projectedOt = new Vector3[maxFaces];

        for (var g = 0; g < groups; g++)
        {
            var faces = _groupFaceCount[g];
            var first = _groupFaceOffset[g];
            var uniqueSubGroups = 0;

            // The reference projects every pair of the group's triangles anew, onto the normal of the one vertex
            // they share: once a triangle gives the same.
            var n = Normal(_groupVertex[g]);
            for (var i = 0; i < faces; i++)
            {
                var f = _groupTriangles[first + i];
                projectedOs[i] = ProjectAndNormalize(_os[f], n);
                projectedOt[i] = ProjectAndNormalize(_ot[f], n);
            }

            for (var i = 0; i < faces; i++)
            {
                var f = _groupTriangles[first + i];
                int index;
                if (_assignedGroup[f * 3] == g) index = 0;
                else if (_assignedGroup[f * 3 + 1] == g) index = 1;
                else index = 2;

                var memberCount = 0;
                for (var j = 0; j < faces; j++)
                {
                    var t = _groupTriangles[first + j];
                    var any = ((_flags[f] | _flags[t]) & GroupWithAny) != 0;
                    var sameFace = _orgFace[f] == _orgFace[t];
                    var cosS = Dot(projectedOs[i], projectedOs[j]);
                    var cosT = Dot(projectedOt[i], projectedOt[j]);
                    if (any || sameFace || (cosS > thresholdCos && cosT > thresholdCos)) members[memberCount++] = t;
                }

                if (memberCount > 1) Sort(members, 0, memberCount - 1, SortSeed);

                var l = 0;
                while (l < uniqueSubGroups && !members.AsSpan(0, memberCount).SequenceEqual(subGroups[l])) ++l;

                if (l == uniqueSubGroups)
                {
                    subGroups[l] = members.AsSpan(0, memberCount).ToArray();
                    subGroupTangents[l] = EvaluateTangent(members, memberCount, _groupVertex[g]);
                    ++uniqueSubGroups;
                }

                var corner = _orgFace[f] * 3 + index;
                _tangents[corner] = subGroupTangents[l];
                _orients[corner] = _groupOrient[g];
                _derived[corner] = true;
            }
        }
    }

    private Vector3 EvaluateTangent(int[] faces, int count, int vertex)
    {
        var sum = Vector3.Zero;
        for (var face = 0; face < count; face++)
        {
            var f = faces[face];
            if ((_flags[f] & GroupWithAny) != 0) continue;

            int i;
            if (_triList[3 * f] == vertex) i = 0;
            else if (_triList[3 * f + 1] == vertex) i = 1;
            else i = 2;

            var index = _triList[3 * f + i];
            var n = Normal(index);
            var vOs = ProjectAndNormalize(_os[f], n);

            var i2 = _triList[3 * f + (i < 2 ? i + 1 : 0)];
            var i0 = _triList[3 * f + (i > 0 ? i - 1 : 2)];

            var p0 = Position(i0);
            var p1 = Position(index);
            var p2 = Position(i2);
            var v1 = ProjectAndNormalize(p0 - p1, n);
            var v2 = ProjectAndNormalize(p2 - p1, n);

            // Each triangle counts by its angle at the vertex.
            var cos = Dot(v1, v2);
            cos = cos > 1 ? 1 : (cos < -1 ? -1 : cos);
            var angle = (float)Math.Acos(cos);

            sum += angle * vOs;
        }

        return NotZero(sum) ? Normalize(sum) : sum;
    }
}
