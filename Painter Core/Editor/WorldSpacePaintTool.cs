using System.IO;
using QuizCanners.Inspect;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEditor.Overlays;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace PainterTool
{
    [EditorTool("World Space Paint", typeof(MeshRenderer))]
    internal sealed class WorldSpacePaintTool : EditorTool
    {
        internal static WorldSpacePaintTool Active { get; private set; }

        private const float MinimumRadius = 0.0001f;

        [SerializeField] private Color _color = Color.white;
        [SerializeField] private float _radius = 0.25f;

        private MaterialPropertyBlock _originalProperties;
        private MaterialPropertyBlock _previewProperties;
        private GUIContent _icon;
        private MeshRenderer _renderer;
        private MeshFilter _filter;
        private MeshCollider _pickCollider;
        private Scene _pickScene;

        private WorldSpaceBrush _brush;
        private RenderTexture _canvas;
        private RenderTexture _previous;
        private RenderTexture _undo;
        private Material _sourceMaterial;
        private string _textureProperty;
        private bool _srgb;
        private bool _dirty;
        private bool _undoDirty;
        private bool _painting;
        private bool _hasPreviousHit;
        private Vector3 _previousHit;
        private Vector2 _previousTile;
        private int _submesh;
        private int _hotControl;
        private SceneView _strokeView;

        public override GUIContent toolbarIcon =>
            _icon ??= new GUIContent(EditorGUIUtility.IconContent("Grid.PaintTool").image ?? Icon.Painter.GetIcon().texture,
                "World Space Paint");

        public override bool IsAvailable() =>
            Selection.count == 1 && target is MeshRenderer renderer &&
            renderer.gameObject.scene.IsValid() && !EditorUtility.IsPersistent(renderer) &&
            renderer.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh;

        public override void OnActivated()
        {
            Active = this;
            _renderer = (MeshRenderer)target;
            _filter = _renderer.GetComponent<MeshFilter>();
            _submesh = 0;
        }

        public override void OnWillBeDeactivated() => EndSession();
        private void OnDisable() => EndSession();

        private void EndSession()
        {
            EndStroke();
            ReleasePreview();

            if (_pickScene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(_pickScene);
                _pickScene = default;
            }

            if (Active == this)
                Active = null;
        }

        private void ReleasePreview()
        {
            if (_canvas && _renderer && _submesh < _renderer.sharedMaterials.Length)
                _renderer.SetPropertyBlock(_originalProperties, _submesh);

            Release(ref _canvas);
            Release(ref _previous);
            Release(ref _undo);
            _brush?.Dispose();
            _brush = null;
            _sourceMaterial = null;
            _dirty = false;
            SceneView.RepaintAll();
        }

        private static void Release(ref RenderTexture texture)
        {
            if (texture)
                RenderTexture.ReleaseTemporary(texture);
            texture = null;
        }

        private void EndStroke()
        {
            if (_hotControl != 0 && GUIUtility.hotControl == _hotControl)
                GUIUtility.hotControl = 0;

            _hotControl = 0;
            _strokeView = null;
            _hasPreviousHit = false;
            _painting = false;
        }

        private static string GetTextureProperty(Material material)
        {
            if (!material)
                return null;

            if (material.HasTexture("_BaseMap"))
                return "_BaseMap";
            if (material.HasTexture("_MainTex"))
                return "_MainTex";
            return null;
        }

        private bool TryHit(Ray ray, Mesh mesh, Matrix4x4 localToWorld, out Vector3 worldHit, out Vector3 worldNormal, out Vector2 uv)
        {
            if (!_pickCollider)
            {
                _pickScene = EditorSceneManager.NewPreviewScene();
                var proxy = new GameObject("Playtime Painter Picking") { hideFlags = HideFlags.HideAndDontSave };
                SceneManager.MoveGameObjectToScene(proxy, _pickScene);
                _pickCollider = proxy.AddComponent<MeshCollider>();
            }

            if (_pickCollider.sharedMesh != mesh)
                _pickCollider.sharedMesh = mesh;

            var inverse = localToWorld.inverse;
            var localRay = new Ray(inverse.MultiplyPoint3x4(ray.origin), inverse.MultiplyVector(ray.direction));
            worldHit = default;
            worldNormal = default;
            uv = default;

            if (!_pickCollider.Raycast(localRay, out var hit, float.MaxValue))
                return false;

            var triangle = hit.triangleIndex;
            for (int i = 0; i < _submesh; i++)
                triangle -= (int)mesh.GetIndexCount(i) / 3;

            if (triangle < 0 || triangle >= mesh.GetIndexCount(_submesh) / 3)
                return false;

            uv = hit.textureCoord;
            worldHit = localToWorld.MultiplyPoint3x4(hit.point);
            worldNormal = inverse.transpose.MultiplyVector(hit.normal).normalized;
            return true;
        }

        public override void OnToolGUI(EditorWindow window)
        {
            if (window is not SceneView sceneView || !_renderer || !_filter || (_strokeView && _strokeView != sceneView))
                return;

            if (EditorApplication.isPlayingOrWillChangePlaymode || !_renderer.enabled || !_renderer.gameObject.activeInHierarchy)
            {
                EndStroke();
                return;
            }

            var evt = Event.current;
            int control = GUIUtility.GetControlID(FocusType.Passive);

            if (_hotControl != 0 && ((evt.type == EventType.MouseUp && evt.button == 0) ||
                                    (evt.type == EventType.KeyDown && evt.keyCode == KeyCode.Escape)))
            {
                EndStroke();
                evt.Use();
                return;
            }

            if (evt.alt || (evt.button != 0 && evt.isMouse))
            {
                _hasPreviousHit = false;
                return;
            }

            bool isPointerEvent = evt.type is EventType.Layout or EventType.MouseMove or EventType.Repaint or
                EventType.MouseDown or EventType.MouseDrag;
            if (!isPointerEvent)
                return;

            var mesh = _filter.sharedMesh;
            var materials = _renderer.sharedMaterials;
            if (!mesh || _submesh >= mesh.subMeshCount || _submesh >= materials.Length)
                return;
            var material = materials[_submesh];
            var property = GetTextureProperty(material);

            if (_canvas && material != _sourceMaterial)
                ReleasePreview();

            var matrix = _renderer.localToWorldMatrix;
            if (property == null || !mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord0) ||
                !TryHit(HandleUtility.GUIPointToWorldRay(evt.mousePosition), mesh, matrix, out var point, out var normal, out var uv))
            {
                _hasPreviousHit = false;
                if (evt.type == EventType.MouseMove)
                    window.Repaint();
                return;
            }

            if (evt.type == EventType.Layout)
            {
                HandleUtility.AddDefaultControl(control);
                return;
            }

            if (evt.type == EventType.Repaint)
            {
                using (new Handles.DrawingScope(_color))
                    Handles.DrawWireDisc(point, normal, _radius);
            }
            if (evt.type == EventType.MouseMove)
                window.Repaint();

            bool start = evt.type == EventType.MouseDown && HandleUtility.nearestControl == control && GUIUtility.hotControl == 0;
            if (!start && (evt.type != EventType.MouseDrag || !_painting || GUIUtility.hotControl != _hotControl))
                return;

            if (start)
            {
                if (!TryStartPreview(material, property))
                    return;

                _undo ??= RenderTexture.GetTemporary(_canvas.descriptor);
                Graphics.Blit(_canvas, _undo);
                _undoDirty = _dirty;
                GUIUtility.hotControl = _hotControl = control;
                _painting = true;
                _strokeView = sceneView;
            }

            var tiling = material.GetTextureScale(property);
            var offset = material.GetTextureOffset(property);
            // Paint the texture tile under the current hit. Stop interpolation across tile boundaries.
            var tiledUv = Vector2.Scale(uv, tiling) + offset;
            var tile = new Vector2(Mathf.Floor(tiledUv.x), Mathf.Floor(tiledUv.y));
            var st = new Vector4(tiling.x, tiling.y, offset.x - tile.x, offset.y - tile.y);
            var from = _hasPreviousHit && !start && tile == _previousTile ? _previousHit : point;
            _previousTile = tile;
            _brush.Paint(_canvas, _previous, mesh, matrix, _submesh, st, from, point, _radius, _color);
            _dirty = _hasPreviousHit = true;
            _previousHit = point;
            evt.Use();
            window.Repaint();
        }

        private bool TryStartPreview(Material material, string property)
        {
            if (_canvas)
                return true;

            var shader = Resources.Load<Shader>("WorldSpaceBrush");
            if (!shader || !shader.isSupported)
            {
                Debug.LogError("Playtime Painter could not load the World Space Brush shader.", _renderer);
                return false;
            }

            _originalProperties ??= new MaterialPropertyBlock();
            _previewProperties ??= new MaterialPropertyBlock();
            int textureId = Shader.PropertyToID(property);
            _renderer.GetPropertyBlock(_originalProperties, _submesh);
            var source = _originalProperties.GetTexture(textureId) ?? material.GetTexture(textureId);
            _srgb = !source || GraphicsFormatUtility.IsSRGBFormat(source.graphicsFormat);
            int width = source ? source.width : 1024;
            int height = source ? source.height : 1024;
            var format = _srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear;

            _canvas = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, format);
            _previous = RenderTexture.GetTemporary(_canvas.descriptor);
            _canvas.filterMode = source ? source.filterMode : FilterMode.Bilinear;
            _canvas.wrapMode = source ? source.wrapMode : TextureWrapMode.Repeat;
            Graphics.Blit(source ? source : Texture2D.whiteTexture, _canvas);

            _brush = new WorldSpaceBrush(shader);
            _sourceMaterial = material;
            _textureProperty = property;

            _renderer.GetPropertyBlock(_previewProperties, _submesh);
            if (_previewProperties.isEmpty)
                _renderer.GetPropertyBlock(_previewProperties);
            _previewProperties.SetTexture(textureId, _canvas);
            _renderer.SetPropertyBlock(_previewProperties, _submesh);
            return true;
        }

        internal void DrawSettings()
        {
            if (!_renderer || !_filter || !_filter.sharedMesh)
                return;

            var materials = _renderer.sharedMaterials;
            int count = Mathf.Min(materials.Length, _filter.sharedMesh.subMeshCount);
            if (count == 0)
            {
                EditorGUILayout.HelpBox("The mesh needs a material.", MessageType.Info);
                return;
            }

            using (new EditorGUI.DisabledScope(_dirty || _painting))
            {
                if (count > 1)
                {
                    var entries = new string[count];
                    for (int i = 0; i < count; i++)
                        entries[i] = materials[i] ? materials[i].name : $"Slot {i + 1}";
                    int selected = EditorGUILayout.Popup("Material", Mathf.Min(_submesh, count - 1), entries);
                    if (selected != _submesh)
                    {
                        ReleasePreview();
                        _submesh = selected;
                    }
                }
            }

            if (_submesh >= count || GetTextureProperty(materials[_submesh]) == null)
            {
                EditorGUILayout.HelpBox("Choose a material with a Base Map or Main Texture.", MessageType.Info);
                return;
            }

            _color = EditorGUILayout.ColorField("Color", _color);
            EditorGUI.BeginChangeCheck();
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Radius");
                float radius = EditorGUILayout.DelayedFloatField(_radius, GUILayout.Width(65));
                if (!float.IsNaN(radius) && !float.IsInfinity(radius))
                    _radius = Mathf.Max(MinimumRadius, radius);
            }

            float sliderMax = Mathf.Max(MinimumRadius * 2f, Mathf.Max(_renderer.bounds.extents.magnitude, _radius));
            Rect sliderRect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
            _radius = GUI.HorizontalSlider(sliderRect, _radius, MinimumRadius, sliderMax);
            if (EditorGUI.EndChangeCheck())
                SceneView.RepaintAll();

            if (_dirty)
                EditorGUILayout.LabelField("Unsaved preview", EditorStyles.miniLabel);

            using (new EditorGUI.DisabledScope(_painting))
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!_undo))
                    if (GUILayout.Button("Undo Stroke"))
                    {
                        Graphics.Blit(_undo, _canvas);
                        _dirty = _undoDirty;
                        Release(ref _undo);
                        SceneView.RepaintAll();
                    }

                using (new EditorGUI.DisabledScope(!_canvas))
                    if (GUILayout.Button("Discard"))
                        ReleasePreview();

                using (new EditorGUI.DisabledScope(!_dirty))
                    if (GUILayout.Button("Save & Apply…"))
                        SaveAndApply();
            }
        }

        private void SaveAndApply()
        {
            var path = EditorUtility.SaveFilePanelInProject("Save Painted Texture", _renderer.name + " Paint", "png", "");
            if (string.IsNullOrEmpty(path))
                return;

            SaveAndApply(path);
        }

        private void SaveAndApply(string path)
        {
            path = AssetDatabase.GenerateUniqueAssetPath(path);
            var materialPath = AssetDatabase.GenerateUniqueAssetPath(Path.ChangeExtension(path, ".mat"));
            var readback = new Texture2D(_canvas.width, _canvas.height, TextureFormat.RGBA32, false, !_srgb);

            RenderTexture previousActive = RenderTexture.active;
            try
            {
                RenderTexture.active = _canvas;
                readback.ReadPixels(new Rect(0, 0, _canvas.width, _canvas.height), 0, 0, false);
                File.WriteAllBytes(path, readback.EncodeToPNG());
            }
            finally
            {
                RenderTexture.active = previousActive;
                DestroyImmediate(readback);
            }

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            if (AssetImporter.GetAtPath(path) is TextureImporter importer)
            {
                importer.sRGBTexture = _srgb;
                importer.npotScale = TextureImporterNPOTScale.None;
                importer.maxTextureSize = Mathf.Max(importer.maxTextureSize,
                    Mathf.NextPowerOfTwo(Mathf.Max(_canvas.width, _canvas.height)));
                importer.textureCompression = TextureImporterCompression.Uncompressed;
                importer.filterMode = _canvas.filterMode;
                importer.wrapMode = _canvas.wrapMode;
                importer.SaveAndReimport();
            }

            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (!texture)
                return;

            var material = new Material(_sourceMaterial);
            material.SetTexture(_textureProperty, texture);
            AssetDatabase.CreateAsset(material, materialPath);

            var materials = _renderer.sharedMaterials;
            ReleasePreview();
            Undo.RecordObject(_renderer, "Apply Painted Material");
            materials[_submesh] = material;
            _renderer.sharedMaterials = materials;
            PrefabUtility.RecordPrefabInstancePropertyModifications(_renderer);
        }
    }

    [Overlay(typeof(SceneView), "World Space Paint", true,
        defaultDockZone = DockZone.RightColumn, defaultDockPosition = DockPosition.Top)]
    internal sealed class WorldSpacePaintOverlay : Overlay, ITransientOverlay
    {
        public bool visible => WorldSpacePaintTool.Active;

        public override VisualElement CreatePanelContent()
        {
            var controls = new IMGUIContainer(() => WorldSpacePaintTool.Active?.DrawSettings());
            controls.style.minWidth = 255;
            return controls;
        }
    }
}
