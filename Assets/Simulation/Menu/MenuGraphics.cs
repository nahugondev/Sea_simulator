using UnityEngine;
using UnityEngine.UIElements;

namespace SeaSim.Menu
{
    /// <summary>
    /// A small circular arrow ("back to the start"), drawn with vectors so it does not depend on a font having the
    /// glyph. Its colour is the element's text colour, so hover styles in the USS apply to it.
    /// </summary>
    public class ResetIcon : VisualElement
    {
        public ResetIcon()
        {
            generateVisualContent += Draw;
            pickingMode = PickingMode.Position;
        }

        void Draw(MeshGenerationContext context)
        {
            var r = contentRect;
            if (r.width <= 0f) return;
            var painter = context.painter2D;
            Color color = resolvedStyle.color;
            Vector2 c = r.center;
            float radius = Mathf.Min(r.width, r.height) * 0.36f;

            // Three quarters of a circle, open at the top right...
            painter.strokeColor = color;
            painter.lineWidth = Mathf.Max(1.5f, radius * 0.28f);
            painter.lineCap = LineCap.Round;
            painter.BeginPath();
            painter.Arc(c, radius, Angle.Degrees(-60f), Angle.Degrees(210f));
            painter.Stroke();

            // ...ending in an arrow head that points back along it.
            Vector2 tip = c + new Vector2(Mathf.Cos(-60f * Mathf.Deg2Rad), Mathf.Sin(-60f * Mathf.Deg2Rad)) * radius;
            float s = radius * 0.75f;
            painter.fillColor = color;
            painter.BeginPath();
            painter.MoveTo(tip + new Vector2(s * 0.9f, -s * 0.1f));
            painter.LineTo(tip + new Vector2(-s * 0.15f, -s * 0.75f));
            painter.LineTo(tip + new Vector2(-s * 0.05f, s * 0.55f));
            painter.ClosePath();
            painter.Fill();
        }
    }

    /// <summary>
    /// Time taken by each of the last frames (teal) and by the fish simulation in it (amber), in milliseconds, with the
    /// 60 and 30 images per second marks. The scale grows when frames take longer than 33 ms.
    /// </summary>
    public class FrameGraph : VisualElement
    {
        const int Samples = 240;
        const float SixtyFps = 1000f / 60f, ThirtyFps = 1000f / 30f;
        static readonly Color FrameColor = new Color(0.36f, 0.79f, 0.65f);
        static readonly Color SimulationColor = new Color(0.94f, 0.62f, 0.15f);
        static readonly Color MarkColor = new Color(1f, 1f, 1f, 0.18f);

        readonly float[] frame = new float[Samples], simulation = new float[Samples];
        int next, count;

        public FrameGraph()
        {
            AddToClassList("frame-graph");
            generateVisualContent += Draw;
        }

        public void Push(float frameMs, float simulationMs)
        {
            frame[next] = frameMs;
            simulation[next] = simulationMs;
            next = (next + 1) % Samples;
            count = Mathf.Min(count + 1, Samples);
        }

        void Draw(MeshGenerationContext context)
        {
            var r = contentRect;
            if (r.width <= 0f || count < 2) return;
            float top = ThirtyFps * 1.15f;
            for (int k = 0; k < count; k++) top = Mathf.Max(top, frame[k] * 1.05f);

            var painter = context.painter2D;
            painter.lineWidth = 1f;
            painter.strokeColor = MarkColor;
            foreach (float mark in new[] { SixtyFps, ThirtyFps })
            {
                float y = r.yMax - mark / top * r.height;
                painter.BeginPath();
                painter.MoveTo(new Vector2(r.xMin, y));
                painter.LineTo(new Vector2(r.xMax, y));
                painter.Stroke();
            }
            Line(painter, r, top, simulation, SimulationColor);
            Line(painter, r, top, frame, FrameColor);
        }

        void Line(Painter2D painter, Rect r, float top, float[] values, Color color)
        {
            painter.strokeColor = color;
            painter.lineWidth = 1.5f;
            painter.lineJoin = LineJoin.Round;
            painter.BeginPath();
            for (int k = 0; k < count; k++)
            {
                // Oldest on the left, newest on the right.
                int i = (next - count + k + Samples) % Samples;
                var p = new Vector2(r.xMin + r.width * k / (Samples - 1f), r.yMax - Mathf.Min(values[i] / top, 1f) * r.height);
                if (k == 0) painter.MoveTo(p); else painter.LineTo(p);
            }
            painter.Stroke();
        }
    }
}
