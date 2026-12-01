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
        private const int CursorSize = 32;
        private const float PaletteButtonWidth = 24f;
        private static readonly int BrushControl = "WorldSpacePaint".GetHashCode();
        private static readonly GUIContent RadiusLabel = new GUIContent("Radius", "World units. Use [ and ] in the Scene view to resize the brush.");
        private static GUIContent _undoIcon;
        private static GUIContent _redoIcon;
        private static GUIContent _revertIcon;
        private static GUIContent _applyIcon;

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
        private bool _strokeUndone;
        private bool _painting;
        private bool _hasPreviousHit;
        private Vector3 _previousHit;
        private Vector2 _previousTile;
        private int _submesh;
        private int _hotControl;
        private SceneView _strokeView;
        private SceneView _cursorView;
        private VisualElement _cursorViewport;
        private StyleCursor _previousCursor;
        private Texture2D _brushCursor;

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
            var materials = _renderer.sharedMaterials;
            _submesh = 0;
            for (int i = 0; i < Mathf.Min(materials.Length, _filter.sharedMesh.subMeshCount); i++)
                if (GetTextureProperty(materials[i]) != null)
                {
                    _submesh = i;
                    break;
                }
            SceneView.beforeSceneGui += BeforeSceneGUI;
            SceneView.RepaintAll();
        }

        public override void OnWillBeDeactivated() => EndSession();
        private void OnDisable() => EndSession();

        private void EndSession()
        {
            SceneView.beforeSceneGui -= BeforeSceneGUI;
            EndStroke();
            ReleasePreview();
            RestoreCursor();
            if (_brushCursor)
                DestroyImmediate(_brushCursor);
            _brushCursor = null;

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
            _strokeUndone = false;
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

        // Capture the stroke before Unity's rectangle selection handles the same mouse press.
        private void BeforeSceneGUI(SceneView view)
        {
            if (Event.current.type != EventType.Repaint)
                HandleSceneGUI(view);
        }

        public override void OnToolGUI(EditorWindow window)
        {
            if (window is SceneView view && Event.current.type == EventType.Repaint)
                HandleSceneGUI(view);
        }

        private void HandleSceneGUI(SceneView sceneView)
        {
            if (!_renderer || !_filter || (_strokeView && _strokeView != sceneView))
                return;

            if (EditorApplication.isPlayingOrWillChangePlaymode || !_renderer.enabled || !_renderer.gameObject.activeInHierarchy)
            {
                EndStroke();
                if (_cursorView == sceneView)
                    RestoreCursor();
                return;
            }

            var evt = Event.current;

            if (evt.type == EventType.KeyDown && evt.modifiers == EventModifiers.None &&
                !EditorGUIUtility.editingTextField && (evt.keyCode == KeyCode.LeftBracket || evt.keyCode == KeyCode.RightBracket))
            {
                SetRadius(_radius * (evt.keyCode == KeyCode.LeftBracket ? 0.8f : 1.25f));
                evt.Use();
                return;
            }

            if (_hotControl != 0 && ((evt.type == EventType.MouseUp && evt.button == 0) ||
                                    (evt.type == EventType.KeyDown && evt.keyCode == KeyCode.Escape)))
            {
                EndStroke();
                evt.Use();
                return;
            }

            if (Tools.viewToolActive || evt.alt || (evt.isMouse && (evt.button != 0 || evt.shift || evt.command || evt.control)))
            {
                _hasPreviousHit = false;
                if (_cursorView == sceneView)
                    RestoreCursor();
                return;
            }

            if (evt.type == EventType.MouseLeaveWindow && _cursorView == sceneView)
                RestoreCursor();

            bool isPointerEvent = evt.type is EventType.MouseMove or EventType.Repaint or
                EventType.MouseDown or EventType.MouseDrag;
            if (!isPointerEvent)
                return;

            var mesh = _filter.sharedMesh;
            var materials = _renderer.sharedMaterials;
            if (!mesh || _submesh >= mesh.subMeshCount || _submesh >= materials.Length)
            {
                if (_cursorView == sceneView)
                    RestoreCursor();
                return;
            }
            var material = materials[_submesh];
            var property = GetTextureProperty(material);

            if (_canvas && material != _sourceMaterial)
                ReleasePreview();

            var matrix = _renderer.localToWorldMatrix;
            if (property == null || !mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord0) ||
                !TryHit(HandleUtility.GUIPointToWorldRay(evt.mousePosition), mesh, matrix, out var point, out var normal, out var uv))
            {
                _hasPreviousHit = false;
                if (_cursorView == sceneView)
                    RestoreCursor();
                if (evt.type == EventType.MouseMove)
                    sceneView.Repaint();
                return;
            }

            if (evt.isMouse || EditorWindow.mouseOverWindow == sceneView)
                ApplyBrushCursor(sceneView);

            if (evt.type == EventType.Repaint && EditorWindow.mouseOverWindow == sceneView)
            {
                using (new Handles.DrawingScope(Color.black))
                    Handles.DrawWireDisc(point, normal, _radius, 2.5f);
                using (new Handles.DrawingScope(Color.white))
                    Handles.DrawWireDisc(point, normal, _radius, 1f);
            }
            if (evt.type == EventType.MouseMove)
                sceneView.Repaint();

            bool start = evt.type == EventType.MouseDown && GUIUtility.hotControl == 0;
            if (!start && (evt.type != EventType.MouseDrag || !_painting || GUIUtility.hotControl != _hotControl))
                return;

            if (start)
            {
                if (!TryStartPreview(material, property))
                    return;

                _undo ??= RenderTexture.GetTemporary(_canvas.descriptor);
                Graphics.Blit(_canvas, _undo);
                _undoDirty = _dirty;
                _strokeUndone = false;
                GUIUtility.hotControl = _hotControl = GUIUtility.GetControlID(BrushControl, FocusType.Passive);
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
            sceneView.Repaint();
        }

        private void ApplyBrushCursor(SceneView sceneView)
        {
            if (_cursorView == sceneView)
                return;

            var viewport = sceneView.rootVisualElement.Q<IMGUIContainer>("unity-scene-view-camera-rect");
            if (viewport == null)
                return;

            RestoreCursor();
            if (!_brushCursor)
            {
                var icon = Icon.Painter.GetIcon().texture;
                if (!icon)
                    return;

                var buffer = RenderTexture.GetTemporary(CursorSize, CursorSize);
                var previous = RenderTexture.active;
                try
                {
                    Graphics.Blit(icon, buffer);
                    RenderTexture.active = buffer;
                    _brushCursor = new Texture2D(CursorSize, CursorSize, TextureFormat.RGBA32, false)
                    {
                        alphaIsTransparency = true,
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    _brushCursor.ReadPixels(new Rect(0, 0, CursorSize, CursorSize), 0, 0);
                    _brushCursor.Apply(false);
                }
                finally
                {
                    RenderTexture.active = previous;
                    RenderTexture.ReleaseTemporary(buffer);
                }
            }

            _cursorView = sceneView;
            _cursorViewport = viewport;
            _previousCursor = viewport.style.cursor;
            viewport.style.cursor = new UnityEngine.UIElements.Cursor { texture = _brushCursor, hotspot = new Vector2(3, 26) };
        }

        private void RestoreCursor()
        {
            if (_cursorViewport != null)
                _cursorViewport.style.cursor = _previousCursor;
            _cursorViewport = null;
            _cursorView = null;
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
                    int selected = EditorGUILayout.Popup(Mathf.Min(_submesh, count - 1), entries);
                    if (selected != _submesh)
                    {
                        ReleasePreview();
                        _submesh = selected;
                    }
                }
            }

            var material = _submesh < count ? materials[_submesh] : null;
            var property = GetTextureProperty(material);
            if (property == null)
            {
                EditorGUILayout.HelpBox("Choose a material with a Base Map or Main Texture.", MessageType.Info);
                return;
            }

            _undoIcon ??= new GUIContent(Icon.Undo.GetIcon().texture, "Undo the last stroke");
            _redoIcon ??= new GUIContent(Icon.Redo.GetIcon().texture, "Redo the last stroke");
            _revertIcon ??= new GUIContent(Icon.Refresh.GetIcon().texture, "Revert the unsaved preview");
            _applyIcon ??= new GUIContent(Icon.Save.GetIcon().texture, "Save & Apply…");

            using (new EditorGUILayout.HorizontalScope())
            {
                var swatch = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight, GUILayout.Width(48f));
                _color = EditorGUI.ColorField(swatch, GUIContent.none, _color, false, true, false);
                GUILayout.FlexibleSpace();
                if (PaletteButton(_undoIcon, _undo && !_strokeUndone))
                    ToggleStrokeHistory();
                if (PaletteButton(_redoIcon, _undo && _strokeUndone))
                    ToggleStrokeHistory();
                if (PaletteButton(_revertIcon, _canvas))
                    ReleasePreview();
                if (PaletteButton(_applyIcon, _dirty))
                    SaveAndApply();
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(RadiusLabel, GUILayout.ExpandWidth(true));
                SetRadius(EditorGUILayout.DelayedFloatField(_radius, GUILayout.Width(65)));
            }

            float sliderMax = Mathf.Max(MinimumRadius * 2f, Mathf.Max(_renderer.bounds.extents.magnitude, _radius));
            Rect sliderRect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
            SetRadius(GUI.HorizontalSlider(sliderRect, _radius, MinimumRadius, sliderMax));

            using (new EditorGUILayout.HorizontalScope())
            {
                string textureLabel = property == "_BaseMap" ? "Base Map" : "Main Texture";
                GUILayout.Label(new GUIContent(count == 1 ? material.name : textureLabel, textureLabel), EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
                if (_dirty)
                    GUILayout.Label("Unsaved", EditorStyles.miniLabel);
            }
        }

        private bool PaletteButton(GUIContent icon, bool enabled)
        {
            using (new EditorGUI.DisabledScope(!enabled || _painting))
                return GUILayout.Button(icon, EditorStyles.miniButton, GUILayout.Width(PaletteButtonWidth),
                    GUILayout.Height(EditorGUIUtility.singleLineHeight));
        }

        private void SetRadius(float radius)
        {
            if (float.IsNaN(radius) || float.IsInfinity(radius))
                return;

            radius = Mathf.Max(MinimumRadius, radius);
            if (radius == _radius)
                return;

            _radius = radius;
            SceneView.RepaintAll();
        }

        private void ToggleStrokeHistory()
        {
            Graphics.Blit(_canvas, _previous);
            Graphics.Blit(_undo, _canvas);
            Graphics.Blit(_previous, _undo);
            (_dirty, _undoDirty) = (_undoDirty, _dirty);
            _strokeUndone = !_strokeUndone;
            SceneView.RepaintAll();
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
            controls.style.width = 184;
            return controls;
        }
    }
}
