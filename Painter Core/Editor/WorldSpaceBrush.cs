using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace PainterTool
{
    // Rasterize the selected submesh in texture space and measure the stroke in world space.
    internal sealed class WorldSpaceBrush : IDisposable
    {
        private static readonly int Previous = Shader.PropertyToID("_Previous");
        private static readonly int TextureST = Shader.PropertyToID("_TextureST");
        private static readonly int BrushStart = Shader.PropertyToID("_BrushStart");
        private static readonly int BrushSegment = Shader.PropertyToID("_BrushSegment");
        private static readonly int BrushColor = Shader.PropertyToID("_BrushColor");
        private static readonly int InverseRadius = Shader.PropertyToID("_InverseRadius");

        private readonly Material _material;
        private readonly CommandBuffer _commands = new() { name = "Playtime Painter World Space Brush" };
        private readonly MaterialPropertyBlock _properties = new();

        public WorldSpaceBrush(Shader shader)
        {
            _material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        }

        public void Paint(RenderTexture canvas, RenderTexture previous, Mesh mesh, Matrix4x4 localToWorld,
            int submesh, Vector4 textureST, Vector3 from, Vector3 to, float radius, Color color)
        {
            var segment = to - from;
            _properties.SetTexture(Previous, previous);
            _properties.SetVector(TextureST, textureST);
            _properties.SetVector(BrushStart, from);
            _properties.SetVector(BrushSegment, new Vector4(segment.x, segment.y, segment.z,
                1f / Mathf.Max(segment.sqrMagnitude, 1e-12f)));
            _properties.SetFloat(InverseRadius, 1f / radius);
            _properties.SetColor(BrushColor, color);

            _commands.Clear();
            _commands.Blit(canvas, previous);
            _commands.SetRenderTarget(canvas);
            _commands.DrawMesh(mesh, localToWorld, _material, submesh, 0, _properties);
            Graphics.ExecuteCommandBuffer(_commands);
            if (canvas.useMipMap)
                canvas.GenerateMips();
        }

        public void Dispose()
        {
            _commands.Dispose();
            UnityEngine.Object.DestroyImmediate(_material);
        }
    }
}
