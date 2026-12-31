using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace BetterMusicControl.Windows;

internal static class DrawingPrimitives
{
    internal static void DrawEllipticalDisc(ImDrawListPtr draw, Vector2 center, float rx, float ry, uint color, int segments)
    {
        if (rx <= 0.25f || ry <= 0.25f)
        {
            return;
        }

        draw.PathClear();
        for (var i = 0; i < segments; i++)
        {
            var a = i * (MathF.Tau / segments);
            draw.PathLineTo(center + new Vector2(MathF.Cos(a) * rx, MathF.Sin(a) * ry));
        }

        draw.PathFillConvex(color);
    }

    internal static void DrawEllipticalAnnulus(
        ImDrawListPtr draw,
        Vector2 center,
        float innerRx,
        float innerRy,
        float outerRx,
        float outerRy,
        uint color,
        int segments)
    {
        if (outerRx <= 0.25f || outerRy <= 0.25f || segments < 8)
        {
            return;
        }

        // Expand slightly outside outerRx/outerRy to cleanly mask any square cover texture corners
        // while keeping exact perspective-foreshortened ring thickness at every 3D flip angle.
        var step = MathF.Tau / segments;
        var prevCos = 1f;
        var prevSin = 0f;
        for (var i = 1; i <= segments; i++)
        {
            var a = i == segments ? 0f : i * step;
            var curCos = MathF.Cos(a);
            var curSin = MathF.Sin(a);
            var pOut0 = center + new Vector2(prevCos * outerRx, prevSin * outerRy);
            var pOut1 = center + new Vector2(curCos * outerRx, curSin * outerRy);
            var pIn1 = center + new Vector2(curCos * innerRx, curSin * innerRy);
            var pIn0 = center + new Vector2(prevCos * innerRx, prevSin * innerRy);
            draw.AddQuadFilled(pOut0, pOut1, pIn1, pIn0, color);
            prevCos = curCos;
            prevSin = curSin;
        }
    }

    internal static void DrawEllipticalRing(ImDrawListPtr draw, Vector2 center, float rx, float ry, uint color, int segments, float thickness)
    {
        if (rx <= 0.25f || ry <= 0.25f || thickness <= 0.1f)
        {
            return;
        }

        draw.PathClear();
        for (var i = 0; i < segments; i++)
        {
            var a = i * (MathF.Tau / segments);
            draw.PathLineTo(center + new Vector2(MathF.Cos(a) * rx, MathF.Sin(a) * ry));
        }

        draw.PathStroke(color, ImDrawFlags.Closed, thickness);
    }

    // --- Anti-aliased HD vector icon primitives ---

    internal static void DrawRoundCap(ImDrawListPtr draw, Vector2 point, float thickness, uint color) =>
        draw.AddCircleFilled(point, thickness * 0.5f, color, 16);

    internal static void DrawSmoothLine(ImDrawListPtr draw, Vector2 p0, Vector2 p1, uint color, float thickness)
    {
        draw.AddLine(p0, p1, color, thickness);
        DrawRoundCap(draw, p0, thickness, color);
        DrawRoundCap(draw, p1, thickness, color);
    }

    internal static void FillPolygonAA(ImDrawListPtr draw, uint color, ReadOnlySpan<Vector2> points)
    {
        if (points.Length < 3)
        {
            return;
        }

        draw.PathClear();
        for (var i = 0; i < points.Length; i++)
        {
            draw.PathLineTo(points[i]);
        }

        draw.PathFillConvex(color);
    }

    internal static void FillRoundedTriangleAA(ImDrawListPtr draw, uint color, Vector2 p0, Vector2 p1, Vector2 p2, float cornerRadius)
    {
        if (cornerRadius <= 0.1f)
        {
            FillPolygonAA(draw, color, [p0, p1, p2]);
            return;
        }

        static (Vector2 Center, float Radius, float StartAngle, float EndAngle) ComputeCorner(Vector2 prev, Vector2 curr, Vector2 next, float radius)
        {
            var v1 = Vector2.Normalize(prev - curr);
            var v2 = Vector2.Normalize(next - curr);
            var halfAngle = MathF.Acos(Math.Clamp(Vector2.Dot(v1, v2), -0.999f, 0.999f)) * 0.5f;
            var tanHalf = MathF.Tan(halfAngle);
            var dist = radius / MathF.Max(0.15f, tanHalf);
            var maxDist = MathF.Min(Vector2.Distance(prev, curr), Vector2.Distance(next, curr)) * 0.42f;
            if (dist > maxDist)
            {
                dist = maxDist;
                radius = dist * tanHalf;
            }

            var t1 = curr + v1 * dist;
            var t2 = curr + v2 * dist;
            var c = curr + Vector2.Normalize(v1 + v2) * (radius / MathF.Max(0.15f, MathF.Sin(halfAngle)));
            var a1 = MathF.Atan2(t1.Y - c.Y, t1.X - c.X);
            var a2 = MathF.Atan2(t2.Y - c.Y, t2.X - c.X);
            var diff = a2 - a1;
            while (diff > MathF.PI) diff -= MathF.Tau;
            while (diff < -MathF.PI) diff += MathF.Tau;
            return (c, radius, a1, a1 + diff);
        }

        var c0 = ComputeCorner(p2, p0, p1, cornerRadius);
        var c1 = ComputeCorner(p0, p1, p2, cornerRadius);
        var c2 = ComputeCorner(p1, p2, p0, cornerRadius);

        draw.PathClear();
        draw.PathArcTo(c0.Center, c0.Radius, c0.StartAngle, c0.EndAngle, 8);
        draw.PathArcTo(c1.Center, c1.Radius, c1.StartAngle, c1.EndAngle, 8);
        draw.PathArcTo(c2.Center, c2.Radius, c2.StartAngle, c2.EndAngle, 8);
        draw.PathFillConvex(color);
    }

    internal static void DrawArrowHead(ImDrawListPtr draw, uint colorValue, Vector2 tip, Vector2 direction, float unit, float length, float halfWidth)
    {
        var normalized = Vector2.Normalize(direction);
        var normal = new Vector2(-normalized.Y, normalized.X);
        var basePoint = tip - normalized * length * unit;
        FillRoundedTriangleAA(draw, colorValue, tip, basePoint + normal * halfWidth * unit, basePoint - normal * halfWidth * unit, 0.55f * unit);
    }

    internal static void DrawModeLoop(ImDrawListPtr draw, Vector2 center, float unit, uint colorValue, bool single)
    {
        const int segments = 40;
        var stroke = MathF.Max(1.6f, 1.85f * unit);
        draw.PathClear();
        Vector2 firstPt = default;
        for (var i = 0; i <= segments; i++)
        {
            var radians = (6f + 252f * i / segments) * (MathF.PI / 180f);
            var point = center + new Vector2(MathF.Cos(radians) * 7.6f * unit, (0.2f + MathF.Sin(radians) * 7.0f) * unit);
            if (i == 0) firstPt = point;
            draw.PathLineTo(point);
        }

        draw.PathLineTo(center + new Vector2(5.2f * unit, -5.7f * unit));
        draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
        DrawRoundCap(draw, firstPt, stroke, colorValue);
        DrawArrowHead(draw, colorValue, center + new Vector2(9.2f * unit, -5.0f * unit), new Vector2(1f, 0.18f), unit, 4.2f, 2.9f);

        if (single)
        {
            var top = center + new Vector2(0f, -2.7f * unit);
            var bottom = center + new Vector2(0f, 3.2f * unit);
            var serif = center + new Vector2(-1.8f * unit, -1.0f * unit);
            draw.PathClear();
            draw.PathLineTo(serif);
            draw.PathLineTo(top);
            draw.PathLineTo(bottom);
            draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
            DrawRoundCap(draw, serif, stroke, colorValue);
            DrawRoundCap(draw, bottom, stroke, colorValue);
        }
    }

    internal static void DrawCubic(ImDrawListPtr draw, Vector2 center, float unit, uint colorValue, Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float thickness)
    {
        var stroke = MathF.Max(1.6f, thickness * unit);
        var a0 = center + p0 * unit;
        draw.PathClear();
        draw.PathLineTo(a0);
        draw.PathBezierCubicCurveTo(center + p1 * unit, center + p2 * unit, center + p3 * unit, 24);
        draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
        DrawRoundCap(draw, a0, stroke, colorValue);
    }

    internal static void SetTooltip(
        Configuration config,
        string text,
        float? uiScale = null,
        bool useOverlayFontScale = true)
    {
        var scale = MathF.Max(
            uiScale ?? (useOverlayFontScale ? config.Display.UiScale : ImGuiHelpers.GlobalScale),
            0.01f);
        using var pad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(9f * scale, 7f * scale));
        using var tooltip = ImRaii.Tooltip();
        var fontScale = useOverlayFontScale && config.FontSource == OverlayFontSource.GameAxis
            ? 1f / MathF.Max(ImGuiHelpers.GlobalScale, 0.01f)
            : 1f;
        ImGui.SetWindowFontScale(fontScale * 1.1f);
        ImGui.TextUnformatted(text);
    }

    internal static unsafe void ApplyLayerAlpha(ImDrawListPtr draw, int vertexStart, float alpha)
    {
        if (alpha >= 0.999f)
        {
            return;
        }

        var scale256 = (uint)(Math.Clamp(alpha, 0f, 1f) * 256f + 0.5f);
        var vertices = draw.VtxBuffer;
        var data = vertices.Data;
        var count = vertices.Size;
        if (data == null)
        {
            return;
        }

        for (var index = Math.Max(0, vertexStart); index < count; index++)
        {
            var vertex = data + index;
            var color = vertex->Col;
            var sourceAlpha = (color >> 24) & 0xFFu;
            var targetAlpha = (sourceAlpha * scale256 + 128u) >> 8;
            vertex->Col = (color & 0x00FFFFFFu) | (targetAlpha << 24);
        }
    }
}
