using System;
using System.IO;
using RouteGuide.Config;
using RouteGuide.Data;
using RouteGuide.Core;
using UnityEngine;
using UnityEngine.UI;

namespace RouteGuide.UI;

/// <summary>
/// Screen-space route HUD: a small top banner naming the current objective and
/// the recommended exit. The directional marker lives on the in-game QuickMap
/// (see MapMarkerGuide); this class only carries text + hotkey toasts.
/// Throttled to TickRateHz; per-frame path does no allocations.
/// </summary>
public sealed class WaypointHud : IDisposable
{
    private readonly PluginConfig _cfg;
    private readonly SaveStateReader _state;
    private readonly MapMarkerGuide _mapGuide;

    private GameObject _root = null!;
    private RectTransform _banner = null!;
    private Text _titleText = null!;
    private Text _hintText = null!;
    private Text _toastText = null!;
    private Sprite? _bannerSprite;
    private Font _font = null!;

    private float _toastTimer;
    private string _toastShown = "";
    private bool _toastPrevVisible;

    private float _accum;
    private string _lastTitle = "";
    private string _lastHint = "";

    public WaypointHud(PluginConfig cfg, SaveStateReader state, MapMarkerGuide mapGuide)
    {
        _cfg = cfg;
        _state = state;
        _mapGuide = mapGuide;
    }

    public void Build()
    {
        _root = new GameObject("RouteGuideHUD");
        UnityEngine.Object.DontDestroyOnLoad(_root);

        var canvas = _root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 9000;
        var scaler = _root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;
        _root.AddComponent<GraphicRaycaster>();

        _font = CreateChineseFont();
        if (_font == null)
        {
            Debug.LogError("[RouteGuide] 找不到可用字体，HUD 已禁用。");
            return;
        }

        _bannerSprite = LoadSprite("banner.png");

        // ---- Top banner (art plate + text overlay) ----
        var bannerGo = new GameObject("RouteBanner", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        bannerGo.transform.SetParent(_root.transform, false);
        _banner = (RectTransform)bannerGo.transform;
        _banner.anchorMin = new Vector2(0.5f, 1f);
        _banner.anchorMax = new Vector2(0.5f, 1f);
        _banner.pivot = new Vector2(0.5f, 1f);
        _banner.anchoredPosition = new Vector2(0f, -8f);
        _banner.sizeDelta = new Vector2(720f, 88f);
        var bg = bannerGo.GetComponent<Image>();
        bg.sprite = _bannerSprite;
        bg.color = _bannerSprite != null ? Color.white : new Color(0.04f, 0.03f, 0.08f, 0.8f);
        bg.raycastTarget = false;

        _titleText = MakeText("RouteTitle", _banner, new Vector2(0.5f, 0.5f), new Vector2(0f, 17f), new Vector2(640f, 32f), 22, new Color(1f, 0.86f, 0.4f, 1f));
        _hintText = MakeText("RouteHint", _banner, new Vector2(0.5f, 0.5f), new Vector2(0f, -16f), new Vector2(670f, 28f), 15, new Color(0.93f, 0.94f, 1f, 0.97f));

        // Transient status toast near the bottom-centre (record / teleport / toggles).
        _toastText = MakeText("RouteToast", _root.transform, new Vector2(0.5f, 0f), new Vector2(0f, 150f),
            new Vector2(900f, 52f), 24, new Color(1f, 0.93f, 0.62f, 1f));

        _toastText.gameObject.SetActive(false);
    }

    /// <summary>Show a short-lived status message on screen.</summary>
    public void ShowToast(string message, float seconds = 3f)
    {
        if (_toastText == null) return;
        if (message != _toastShown) { _toastText.text = message; _toastShown = message; }
        _toastTimer = seconds;
    }

    private static Sprite? LoadSprite(string fileName)
    {
        try
        {
            var asm = typeof(WaypointHud).Assembly;
            string? name = null;
            foreach (var n in asm.GetManifestResourceNames())
                if (n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase)) { name = n; break; }
            if (name == null) return null;
            byte[] bytes;
            using (var s = asm.GetManifestResourceStream(name)!)
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                bytes = ms.ToArray();
            }
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!tex.LoadImage(bytes)) return null;
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            return Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);
        }
        catch { return null; }
    }

    private Text MakeText(string name, Transform parent, Vector2 anchor, Vector2 pos, Vector2 size, int fontSize, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
        go.transform.SetParent(parent, false);
        var rt = (RectTransform)go.transform;
        rt.anchorMin = rt.anchorMax = anchor;
        rt.anchoredPosition = pos;
        rt.sizeDelta = size;
        var t = go.GetComponent<Text>();
        t.font = _font; t.fontSize = fontSize; t.color = color;
        t.alignment = TextAnchor.MiddleCenter; t.raycastTarget = false; t.supportRichText = false;
        t.horizontalOverflow = HorizontalWrapMode.Wrap; t.verticalOverflow = VerticalWrapMode.Truncate;
        return t;
    }

    private static Font CreateChineseFont()
    {
        string[] names = { "Microsoft YaHei", "微软雅黑", "SimHei", "黑体", "PingFang SC", "Noto Sans CJK SC", "Arial Unicode MS" };
        foreach (var name in names)
        {
            try
            {
                var f = Font.CreateDynamicFontFromOSFont(name, 24);
                if (f != null && f.HasCharacter('中')) return f;
            }
            catch { }
        }
        return Resources.GetBuiltinResource<Font>("Arial.ttf");
    }

    public void Tick(float deltaTime, RouteNode? target)
    {
        // Toast clock runs independently so hotkey feedback shows even when guide is off.
        if (_toastTimer > 0f)
        {
            _toastTimer -= deltaTime;
            if (!_toastPrevVisible)
            {
                _toastText.gameObject.SetActive(true);
                _toastPrevVisible = true;
            }
        }
        else if (_toastPrevVisible)
        {
            _toastText.gameObject.SetActive(false);
            _toastPrevVisible = false;
        }

        // Only show the route banner while the in-game map is open. During normal
        // gameplay the screen stays clean; hotkey toasts still appear briefly.
        bool mapOpen = _mapGuide != null && _mapGuide.IsQuickMapOpen;
        bool show = (_cfg.Enabled.Value && target != null && mapOpen) || _toastPrevVisible;
        if (_root != null && _root.activeSelf != show) _root.SetActive(show);
        if (!show) return;

        // The in-world diamond indicator is intentionally gone: guidance now
        // lives only on the map (plus brief hotkey toasts).

        _accum += deltaTime;
        float interval = 1f / Mathf.Max(1, _cfg.TickRateHz.Value);
        if (_accum < interval) return;
        _accum = 0f;

        if (target != null) Refresh(target);
    }

    private void Refresh(RouteNode target)
    {
        string title = string.IsNullOrEmpty(target.Zone) ? target.Name : target.Zone + " · " + target.Name;
        if (_cfg.ShowTargetName.Value && title != _lastTitle)
        {
            _titleText.text = title; _lastTitle = title;
        }
        else if (!_cfg.ShowTargetName.Value && _lastTitle.Length != 0)
        {
            _titleText.text = ""; _lastTitle = "";
        }

        const string legend = "黄圈＝目标/下个区域入口";
        string hint;
        if (!string.IsNullOrEmpty(_mapGuide.SuggestedExit))
            hint = legend + "　｜　" + _mapGuide.SuggestedExit;
        else
            hint = legend + "　｜　" + target.Name;
        if (hint != _lastHint) { _hintText.text = hint; _lastHint = hint; }
    }

    public void Dispose()
    {
        if (_root != null) UnityEngine.Object.Destroy(_root);
    }
}
