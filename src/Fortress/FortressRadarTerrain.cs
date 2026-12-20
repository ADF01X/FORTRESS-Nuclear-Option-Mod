using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    internal sealed class FortressRadarTerrain
    {
        private const float RangeStep = 10000f;
        private const float MaxViewRange = 100000f;

        private readonly RawImage ground;
        private readonly Image surveyFallback;
        private readonly RectMask2D viewport;
        private readonly float plotRadius;
        private Vector2 mapSize, ownPosition;
        private Vector2 heading = Vector2.up;
        private Texture2D nativeSource, displayRaster;
        private bool reviewHidden;

        internal float ViewRange { get; private set; } = RangeStep;
        private float DisplayUnitsPerMetre => plotRadius / ViewRange;

        internal FortressRadarTerrain(RawImage ground, Image surveyFallback, RectMask2D viewport, float plotRadius)
        {
            this.ground = ground;
            this.surveyFallback = surveyFallback;
            this.viewport = viewport;
            this.plotRadius = plotRadius;
        }

        internal void Update(GlobalPosition origin, Vector3 forward)
        {
            var horizontal = new Vector2(forward.x, forward.z);
            if (horizontal.sqrMagnitude > .001f) heading = horizontal.normalized;
            ownPosition = Position(origin);

            // MapSettings samples its terrain color atlas using exactly this global X/Z extent.
            var map = NetworkSceneSingleton<LevelInfo>.i?.LoadedMapSettings;
            var size = map != null ? map.MapSize : Vector2.zero;
            bool hasExtent = size.x > 0f && size.y > 0f;
            var raster = hasExtent ? map.TerrainColorMap : null;
            var sprite = hasExtent ? map.MapImage : null;
            if (nativeSource != raster)
            {
                ReleaseRaster();
                nativeSource = raster;
                if (raster != null) displayRaster = MakeDisplayRaster(raster);
                ground.texture = displayRaster != null ? displayRaster : raster;
            }
            if (surveyFallback.sprite != sprite) surveyFallback.sprite = sprite;
            SetReviewHidden(reviewHidden);
            mapSize = size;
            ApplyProjection();
        }

        internal void AdvanceViewRange() =>
            SetViewRange(ViewRange >= MaxViewRange ? RangeStep : ViewRange + RangeStep);

        private void SetViewRange(float range)
        {
            ViewRange = range;
            ApplyProjection();
        }

        private void ApplyProjection()
        {
            var size = mapSize * DisplayUnitsPerMetre;
            // Global X maps to texture right and global Z to texture up. Negative
            // own position moves the map around the centered aircraft symbol.
            var rotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(heading.x, heading.y) * Mathf.Rad2Deg);
            var offset = ToPlot(Vector2.zero);
            Apply(ground.rectTransform);
            Apply(surveyFallback.rectTransform);

            void Apply(RectTransform terrain)
            {
                if (terrain.sizeDelta != size) terrain.sizeDelta = size;
                terrain.localRotation = rotation;
                terrain.anchoredPosition = offset;
            }
        }

        private static Texture2D MakeDisplayRaster(Texture2D native)
        {
            // Preserve the game's geographic pixels while ignoring any alpha packed into the terrain texture.
            const int size = 512;
            var saved = RenderTexture.active;
            var target = RenderTexture.GetTemporary(size,size,0,RenderTextureFormat.ARGB32);
            Texture2D result = null;
            try
            {
                Graphics.Blit(native,target);
                RenderTexture.active = target;
                result = new Texture2D(size,size,TextureFormat.RGBA32,false) { name = "Fortress native terrain for radar" };
                result.ReadPixels(new Rect(0f,0f,size,size),0,0,false);
                var colors = result.GetPixels32();
                for (int i = 0; i < colors.Length; i++)
                {
                    var pixel = colors[i];
                    float light = Mathf.Sqrt((pixel.r*.2126f + pixel.g*.7152f + pixel.b*.0722f)/255f);
                    colors[i] = new Color(.11f+light*.39f+pixel.r/255f*.13f,
                        .20f+light*.50f+pixel.g/255f*.13f,.24f+light*.39f+pixel.b/255f*.13f,1f);
                }
                result.SetPixels32(colors);
                result.Apply(false,true);
                result.wrapMode = TextureWrapMode.Clamp;
                result.filterMode = FilterMode.Bilinear;
                return result;
            }
            catch (System.Exception error)
            {
                if (result != null) Object.Destroy(result);
                Plugin.Log.LogWarning($"Fortress radar could not grade the native terrain raster ({error.Message}).");
                return null;
            }
            finally
            {
                RenderTexture.active = saved;
                RenderTexture.ReleaseTemporary(target);
            }
        }

        internal void ReleaseRaster()
        {
            if (displayRaster != null) Object.Destroy(displayRaster);
            displayRaster = null;
        }

        internal void SetReviewHidden(bool hidden)
        {
            reviewHidden = hidden;
            ground.enabled = !hidden && ground.texture != null;
            surveyFallback.enabled = !hidden && ground.texture == null && surveyFallback.sprite != null;
        }

        internal Vector3 WorldPoint(Vector2 normalizedPlot) => viewport.transform.TransformPoint(normalizedPlot*plotRadius);

        internal static Vector2 Position(GlobalPosition world) => new Vector2(world.x, world.z);

        internal Vector2 ToPlot(Vector2 world)
        {
            var delta = world - ownPosition;
            return new Vector2(delta.x * heading.y - delta.y * heading.x, Vector2.Dot(delta, heading)) * DisplayUnitsPerMetre;
        }

        internal bool TryGetZoomEvidence(out string evidence)
        {
            float original = ViewRange;
            try
            {
                var contact = ownPosition + heading * 15000f;
                SetViewRange(RangeStep);
                bool nearTerrain = TryGetEvidence(out var near);
                float nearContactRadius = ToPlot(contact).magnitude / plotRadius;
                bool steps = true;
                for (float expected = RangeStep * 2f; expected <= MaxViewRange; expected += RangeStep)
                {
                    AdvanceViewRange();
                    steps &= ViewRange == expected && TryGetEvidence(out _);
                }
                bool wideTerrain = TryGetEvidence(out var wide);
                float wideContactRadius = ToPlot(contact).magnitude / plotRadius;
                AdvanceViewRange();
                bool returnedToNear = ViewRange == RangeStep && TryGetEvidence(out _);
                bool passed = nearTerrain && wideTerrain && steps && returnedToNear &&
                    Mathf.Abs(nearContactRadius - 1.5f) < .001f && Mathf.Abs(wideContactRadius - .15f) < .001f;
                evidence = $"{(passed ? "PASS" : "FAIL")};near=[{near}];wide=[{wide}];" +
                    $"contact_15km_radius={nearContactRadius:F2},{wideContactRadius:F2};all_10km_steps={steps};returned_to_near={returnedToNear}";
                return passed;
            }
            finally
            {
                SetViewRange(original);
            }
        }

        internal bool TryGetEvidence(out string evidence)
        {
            var map = NetworkSceneSingleton<LevelInfo>.i?.LoadedMapSettings;
            bool nativeRaster = map != null && nativeSource != null && nativeSource == map.TerrainColorMap && ground.texture != null;
            MaskableGraphic terrain = nativeRaster ? (MaskableGraphic)ground : surveyFallback;
            bool nativeSprite = map != null && map.MapImage != null && surveyFallback.sprite == map.MapImage;
            bool rendered = terrain.isActiveAndEnabled && !terrain.canvasRenderer.cull;
            var terrainRect = terrain.rectTransform;
            bool extentClipped = viewport.isActiveAndEnabled && terrain.maskable &&
                terrainRect.parent == viewport.transform && (!nativeRaster || ground.uvRect == new Rect(0f,0f,1f,1f)) &&
                (terrainRect.rect.size - mapSize * DisplayUnitsPerMetre).sqrMagnitude < .0001f;

            Vector2 first = new Vector2(-mapSize.x, -mapSize.y) * .5f;
            Vector2 last = -first;
            float centerError = PlotOfTerrainCoordinate(ownPosition).magnitude;
            float mapError = Mathf.Max(
                Vector2.Distance(ToPlot(first), PlotOfTerrainCoordinate(first)),
                Vector2.Distance(ToPlot(new Vector2(first.x, last.y)), PlotOfTerrainCoordinate(new Vector2(first.x, last.y))),
                Vector2.Distance(ToPlot(last), PlotOfTerrainCoordinate(last)));
            evidence = $"native_terrain_raster={nativeRaster};native_sprite={nativeSprite};rendered={rendered};" +
                $"clipped_full_sprite={extentClipped};graded_raster={displayRaster != null};" +
                $"extent_m={mapSize.x:0},{mapSize.y:0};view_km={ViewRange / 1000f:0};" +
                $"map_to_plot_width={terrainRect.rect.width / (2f * plotRadius):F3};" +
                $"center_error_ui={centerError:F5};map_track_error_ui={mapError:F5}";
            return (nativeRaster || nativeSprite) && rendered && extentClipped && centerError < .05f && mapError < .05f;

            Vector2 PlotOfTerrainCoordinate(Vector2 at)
            {
                if (mapSize.x <= 0f || mapSize.y <= 0f) return new Vector2(float.PositiveInfinity, 0f);
                var local = Vector2.Scale(new Vector2(at.x / mapSize.x, at.y / mapSize.y), terrainRect.rect.size);
                return viewport.transform.InverseTransformPoint(terrainRect.TransformPoint(local));
            }
        }
    }
}
