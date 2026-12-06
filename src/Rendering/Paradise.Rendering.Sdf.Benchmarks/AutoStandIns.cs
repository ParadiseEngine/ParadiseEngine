using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.Sdf;

namespace Paradise.Rendering.Sdf.Benchmarks;

/// <summary>MEASUREMENT (#493): a stand-in made from a group without a hand: its surface sampled
/// through the CPU field, split into k parts by k-means, and each part fitted with a rounded box
/// along its principal axes, in the part's mean color.</summary>
internal static class AutoStandIns
{
    public static SdfShapeGroup Make(SdfShapeGroup group, int parts, int resolution = 64)
    {
        var field = new SdfField();
        field.Set(CollectionsMarshal.AsSpan(group.Shapes));
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var shape in field.Shapes)
        {
            if (shape.Bounds.W > 1e4f) continue;
            var center = new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);
            min = Vector3.Min(min, center - new Vector3(shape.Bounds.W));
            max = Vector3.Max(max, center + new Vector3(shape.Bounds.W));
        }
        var extent = max - min;
        var step = MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z)) / resolution;

        // Points on the surface, about evenly over its area, each with its material.
        var points = new List<(Vector3 P, SdfMaterial M)>();
        for (var z = min.Z + 0.5f * step; z < max.Z; z += step)
        for (var y = min.Y + 0.5f * step; y < max.Y; y += step)
        for (var x = min.X + 0.5f * step; x < max.X; x += step)
        {
            var p = new Vector3(x, y, z);
            var d = field.Distance(p);
            if (MathF.Abs(d) >= 0.5f * step) continue;
            var q = p - field.Normal(p) * d;
            field.Sample(q, out var material);
            points.Add((q, material));
        }
        var n = points.Count;
        parts = Math.Min(parts, n);
        // With SDF_MEASURE_AUTOSTANDINS_COLOR=w, points cluster by color too: a unit of color counts as
        // w times the group's largest extent, so a part keeps to one material.
        var colorWeight = float.TryParse(Environment.GetEnvironmentVariable("SDF_MEASURE_AUTOSTANDINS_COLOR"), System.Globalization.CultureInfo.InvariantCulture, out var w)
            ? w * MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z)) : 0f;
        (Vector3 P, Vector3 C) Feature(int i) => (points[i].P, (points[i].M.Albedo + points[i].M.Emissive * 0.25f) * colorWeight);
        static float Distance2((Vector3 P, Vector3 C) a, (Vector3 P, Vector3 C) b) => Vector3.DistanceSquared(a.P, b.P) + Vector3.DistanceSquared(a.C, b.C);

        // k-means from farthest-point seeds.
        var centers = new (Vector3 P, Vector3 C)[parts];
        centers[0] = Feature(0);
        var nearest = new float[n];
        Array.Fill(nearest, float.PositiveInfinity);
        for (var c = 1; c < parts; c++)
        {
            var (far, best) = (0, -1f);
            for (var i = 0; i < n; i++)
            {
                nearest[i] = MathF.Min(nearest[i], Distance2(Feature(i), centers[c - 1]));
                if (nearest[i] > best) (far, best) = (i, nearest[i]);
            }
            centers[c] = Feature(far);
        }
        var label = new int[n];
        for (var iteration = 0; iteration < 30; iteration++)
        {
            for (var i = 0; i < n; i++)
            {
                var (bestC, bestD) = (0, float.PositiveInfinity);
                var f = Feature(i);
                for (var c = 0; c < parts; c++)
                {
                    var dd = Distance2(f, centers[c]);
                    if (dd < bestD) (bestC, bestD) = (c, dd);
                }
                label[i] = bestC;
            }
            var sums = new (Vector3 P, Vector3 C)[parts];
            var counts = new int[parts];
            for (var i = 0; i < n; i++)
            {
                var f = Feature(i);
                sums[label[i]] = (sums[label[i]].P + f.P, sums[label[i]].C + f.C);
                counts[label[i]]++;
            }
            for (var c = 0; c < parts; c++) if (counts[c] > 0) centers[c] = (sums[c].P / counts[c], sums[c].C / counts[c]);
        }

        var standIn = new SdfShapeGroup();
        for (var c = 0; c < parts; c++)
        {
            var members = new List<(Vector3 P, SdfMaterial M)>();
            for (var i = 0; i < n; i++) if (label[i] == c) members.Add(points[i]);
            if (members.Count < 4) continue;
            var mean = Vector3.Zero;
            foreach (var m in members) mean += m.P;
            mean /= members.Count;
            // Covariance, then its axes by Jacobi rotations.
            var cov = new double[3, 3];
            foreach (var m in members)
            {
                var d = m.P - mean;
                var v = new double[] { d.X, d.Y, d.Z };
                for (var a = 0; a < 3; a++) for (var b = 0; b < 3; b++) cov[a, b] += v[a] * v[b];
            }
            var axes = Eigenvectors(cov);
            var e1 = axes[0];
            var e2 = axes[1];
            var e3 = Vector3.Normalize(Vector3.Cross(e1, e2));
            // The part's extent along each axis: 2nd to 98th percentile of the points' offsets.
            Vector3 lo, hi;
            {
                var px = members.Select(m => Vector3.Dot(m.P - mean, e1)).OrderBy(v => v).ToArray();
                var py = members.Select(m => Vector3.Dot(m.P - mean, e2)).OrderBy(v => v).ToArray();
                var pz = members.Select(m => Vector3.Dot(m.P - mean, e3)).OrderBy(v => v).ToArray();
                float At(float[] s, float q) => s[Math.Clamp((int)(q * (s.Length - 1)), 0, s.Length - 1)];
                lo = new Vector3(At(px, 0.02f), At(py, 0.02f), At(pz, 0.02f));
                hi = new Vector3(At(px, 0.98f), At(py, 0.98f), At(pz, 0.98f));
            }
            var half = Vector3.Max((hi - lo) * 0.5f, new Vector3(0.01f));
            var mid = (hi + lo) * 0.5f;
            var center = mean + e1 * mid.X + e2 * mid.Y + e3 * mid.Z;
            var transform = new Matrix4x4(
                e1.X, e1.Y, e1.Z, 0f,
                e2.X, e2.Y, e2.Z, 0f,
                e3.X, e3.Y, e3.Z, 0f,
                center.X, center.Y, center.Z, 1f);
            var albedo = Vector3.Zero;
            var emissive = Vector3.Zero;
            float roughness = 0f, metallic = 0f;
            foreach (var m in members)
            {
                albedo += m.M.Albedo;
                emissive += m.M.Emissive;
                roughness += m.M.Roughness;
                metallic += m.M.Metallic;
            }
            var count = (float)members.Count;
            var material = new SdfMaterial(albedo / count, roughness / count, metallic / count, emissive / count);
            var corner = 0.9f * MathF.Min(half.X, MathF.Min(half.Y, half.Z));
            standIn.Shapes.Add(SdfShape.Box(transform, half, corner) with { Material = material, Smoothness = 0.03f });
        }
        return standIn;
    }

    /// <summary>The unit eigenvectors of a symmetric 3x3 matrix, largest eigenvalue first.</summary>
    private static Vector3[] Eigenvectors(double[,] a)
    {
        var m = (double[,])a.Clone();
        var v = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        for (var sweep = 0; sweep < 50; sweep++)
        {
            for (var p = 0; p < 2; p++)
            for (var q = p + 1; q < 3; q++)
            {
                if (Math.Abs(m[p, q]) < 1e-12) continue;
                var theta = (m[q, q] - m[p, p]) / (2 * m[p, q]);
                var t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                if (theta == 0) t = 1;
                var c = 1 / Math.Sqrt(t * t + 1);
                var s = t * c;
                for (var k = 0; k < 3; k++)
                {
                    var mkp = m[k, p];
                    var mkq = m[k, q];
                    m[k, p] = c * mkp - s * mkq;
                    m[k, q] = s * mkp + c * mkq;
                }
                for (var k = 0; k < 3; k++)
                {
                    var mpk = m[p, k];
                    var mqk = m[q, k];
                    m[p, k] = c * mpk - s * mqk;
                    m[q, k] = s * mpk + c * mqk;
                }
                for (var k = 0; k < 3; k++)
                {
                    var vkp = v[k, p];
                    var vkq = v[k, q];
                    v[k, p] = c * vkp - s * vkq;
                    v[k, q] = s * vkp + c * vkq;
                }
            }
        }
        var order = new[] { 0, 1, 2 }.OrderByDescending(i => m[i, i]).ToArray();
        return order.Select(i => Vector3.Normalize(new Vector3((float)v[0, i], (float)v[1, i], (float)v[2, i]))).ToArray();
    }
}
