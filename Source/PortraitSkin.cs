using BepInEx;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.U2D;
using UnityEngine.U2D.Animation;
using UIImage = UnityEngine.UI.Image;

namespace CustomSols;

/// <summary>
/// 對話立繪「逐部件」替換 (骨架 / SpriteSkin 版)。
/// 資料夾：&lt;skin&gt;/Portrait_Yee/Yi_Body.png ... (檔名 = 原 Sprite 名稱)
///
/// 兩種模式 (依 PNG 尺寸自動判斷)：
///  A. 尺寸 = 原 rect × scale        → 只換貼圖：把 PNG 縮放後貼進「合成圖集 RT」，原 Sprite/網格/骨架完全不動
///  B. 尺寸 &gt; 原 rect × scale (任一邊) → 擴展畫布：原圖放在新畫布正中心，四周多出來的部分也能畫。
///        會替這個部件重建一張覆蓋整個新畫布的網格，骨骼權重從原網格內插 (範圍外取最近邊緣)，
///        原圖的位置、大小、擺動方式都不變。
///   例：Yi_Body 原 809x946，scale=1，四周各擴 200 → PNG 做成 1209x1346 (Canvas Size 以中心對齊)
///
/// 可選：Portrait_Yee/_layout.json
///   { "scale": 2, "parts": { "Yi_ArmR": { "scale": 1 } } }
///   scale = PNG 是原圖的幾倍解析度 (預設 1)；parts 可針對單一部件覆蓋 (只對模式 B 有效)
/// </summary>
internal static class PortraitSkin {
    private class PartLayout { public float scale = 0; }
    private class Layout {
        public int scale = 1;
        public int atlasScale = 1; // 舊欄位，相容用
        public Dictionary<string, PartLayout>? parts;
    }
    private class PartInfo { public Texture2D? tex; public Sprite? ext; }

    private const float CellUnits = 4f; // 擴展網格的格子大小 (遊戲單位；ppu=8 時約 32px)

    private static readonly Dictionary<string, Texture2D> textures = new();
    private static readonly Dictionary<string, float> partScale = new();
    private static readonly Dictionary<Sprite, PartInfo> info = new();
    private static readonly PartInfo None = new();
    private static readonly Dictionary<Sprite, Sprite> extToOrig = new();           // 我們建立的 sprite -> 原 sprite
    private static readonly HashSet<Sprite> drawn = new();
    private static readonly Dictionary<Texture, RenderTexture> atlasRT = new();
    private static readonly HashSet<SpriteRenderer> renderers = new();
    private static readonly HashSet<SpriteRenderer> patched = new();
    private static readonly HashSet<SpriteRenderer> skinLogged = new();
    private static readonly Dictionary<SpriteRenderer, int> skinCheck = new();
    private static readonly MaterialPropertyBlock mpb = new();
    private static int globalScale = 1;
    private static int cleanupCounter;

    // UI Image (例如 PhoneCall 的立繪) 用：換成 PNG 做的 Sprite，並依需要擴張 RectTransform
    private class ImgState { public Sprite orig = null!; public Vector2 min, max; }
    private static readonly Dictionary<UIImage, ImgState> imgState = new();
    private static readonly Dictionary<string, Sprite> imgSpriteCache = new();
    private static readonly HashSet<Sprite> imgSprites = new();
    private static readonly HashSet<string> loggedExtra = new();

    // 診斷 / 保險：偵測 SpriteSkin 失效 (部件變成未變形、飄到別處)，自動 disable/enable 一次讓它重新讀取 sprite 資料
    private static readonly System.Reflection.PropertyInfo? isValidProp = typeof(SpriteSkin).GetProperty("isValid",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
    private static readonly Dictionary<SpriteRenderer, int> swapCount = new();
    private static readonly Dictionary<SpriteRenderer, int> lastRefresh = new();
    private static readonly Dictionary<SpriteRenderer, int> skinFail = new();

    private static void CheckSkin(SpriteRenderer r, Sprite sp) {
        var sk = r.GetComponent<SpriteSkin>();
        if (sk == null || isValidProp == null) return;
        // 沒顯示的部件 (目前表情用不到的) SpriteSkin 本來就不會初始化，不算失效
        if (!sk.isActiveAndEnabled || !r.gameObject.activeInHierarchy) return;
        bool valid = (bool)isValidProp.GetValue(sk);
        if (valid) { skinFail.Remove(r); return; }
        if (lastRefresh.TryGetValue(r, out var last) && Time.frameCount - last < 30) return;
        skinFail.TryGetValue(r, out var fails);
        if (fails >= 3) return; // 最多嘗試 3 次，避免一直刷 log
        skinFail[r] = fails + 1;
        lastRefresh[r] = Time.frameCount;
        Log.Warning($"[Portrait] {r.name}: SpriteSkin 失效 (sprite={sp.name}, verts={sp.GetVertexCount()}, bindPoses={sp.GetBindPoses().Length}, bones={sk.boneTransforms?.Length ?? -1})，重新啟用");
        sk.enabled = false;
        sk.enabled = true;
    }

    public static bool HasAny => textures.Count > 0;

    /// <summary>換 Skin / 重載時呼叫</summary>
    public static void Reset() {
        // 先把被我們換掉的 sprite 還原
        foreach (var r in renderers) {
            if (r == null) continue;
            var cur = r.sprite;
            if (cur != null && extToOrig.TryGetValue(cur, out var orig)) r.sprite = orig;
        }
        foreach (var r in patched) if (r != null) r.SetPropertyBlock(null);
        patched.Clear();
        foreach (var kv in imgState) {
            var img = kv.Key;
            if (img == null) continue;
            var rt = img.rectTransform;
            rt.offsetMin = kv.Value.min; rt.offsetMax = kv.Value.max;
            if (img.sprite != null && imgSprites.Contains(img.sprite)) img.sprite = kv.Value.orig;
        }
        imgState.Clear();
        foreach (var s in imgSpriteCache.Values) if (s != null) UnityEngine.Object.Destroy(s);
        imgSpriteCache.Clear();
        imgSprites.Clear();
        loggedExtra.Clear();
        foreach (var rt in atlasRT.Values) if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
        atlasRT.Clear();
        drawn.Clear();
        info.Clear();
        extToOrig.Clear();
        skinLogged.Clear();
        skinCheck.Clear();
        skinFail.Clear();
        textures.Clear();
        partScale.Clear();
        globalScale = 1;
    }

    public static void Load(string skinFolder) {
        Reset();
        string[] dirs;
        try { dirs = Directory.GetDirectories(skinFolder, "Portrait_*", SearchOption.TopDirectoryOnly); } catch { return; }

        foreach (var dir in dirs) {
            var layoutPath = Path.Combine(dir, "_layout.json");
            if (File.Exists(layoutPath)) {
                try {
                    var l = JsonConvert.DeserializeObject<Layout>(File.ReadAllText(layoutPath));
                    if (l != null) {
                        globalScale = Mathf.Clamp(Mathf.Max(globalScale, Mathf.Max(l.scale, l.atlasScale)), 1, 4);
                        if (l.parts != null)
                            foreach (var kv in l.parts)
                                if (kv.Value != null && kv.Value.scale > 0) partScale[kv.Key] = kv.Value.scale;
                    }
                } catch (Exception ex) { Log.Warning($"[Portrait] _layout.json error: {ex.Message}"); }
            }

            foreach (var file in Directory.GetFiles(dir, "*.png", SearchOption.TopDirectoryOnly)) {
                try {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    if (!tex.LoadImage(File.ReadAllBytes(file))) { UnityEngine.Object.Destroy(tex); continue; }
                    tex.wrapMode = TextureWrapMode.Clamp;
                    tex.filterMode = FilterMode.Bilinear;
                    tex.name = name;
                    textures[name] = tex;
                } catch (Exception ex) {
                    Log.Warning($"[Portrait] load {file}: {ex.Message}");
                }
            }
        }
        Log.Info($"[Portrait] loaded {textures.Count} part textures, scale={globalScale}");
        EnsureRunner(); // 沒有圖片時也建立：Runner 同時負責「匯出原圖」的快捷鍵
    }

    // 為什麼需要獨立 Runner：
    // Animator 會在 LateUpdate 之前把部件的 sprite 寫回「原 sprite」；SpriteSkin 的變形計算若在我們換成擴展版之前就跑了，
    // 變形資料 (71 個頂點) 就會套在擴展網格 (702 個頂點) 上 → 網格扭曲。
    // 所以要在 LateUpdate 裡「最早」執行 (DefaultExecutionOrder 最小值)，趕在 SpriteSkin 之前換好。
    private static GameObject? runnerGo;

    private static void EnsureRunner() {
        if (runnerGo != null) return;
        runnerGo = new GameObject("PortraitSkinRunner") { hideFlags = HideFlags.HideAndDontSave };
        UnityEngine.Object.DontDestroyOnLoad(runnerGo);
        runnerGo.AddComponent<PortraitSkinRunner>();
        Log.Info("[Portrait] runner created (execution order -32000)");
    }

    /// <summary>Harmony 呼叫：把這個物件底下所有 SpriteRenderer 註冊進來 (含隱藏的)</summary>
    public static void Register(GameObject root) {
        if (!HasAny || root == null) return;
        foreach (var sr in root.GetComponentsInChildren<SpriteRenderer>(true))
            if (sr != null) renderers.Add(sr);
    }

    /// <summary>放在 CustomSols.LateUpdate，RendererReplace() 之後</summary>
    public static void Apply() {
        if (runnerGo != null) return; // 已由獨立的 Runner 在更早的時機執行，CustomSols 那邊的呼叫不需要了
        Run();
    }

    internal static void Run() {
        if (!HasAny) return;
        if (Time.frameCount % 45 == 0) ScanExtras(); // 對話以外的立繪 (PhoneCall 等)
        if (renderers.Count == 0) return;

        // 診斷：每 300 幀印出「Animator 把原 sprite 換回來、我們又換成擴展版」的次數 (數字接近 300 = 每幀都在互相蓋)
        if (Time.frameCount % 300 == 0 && swapCount.Count > 0) {
            foreach (var kv in swapCount) if (kv.Key != null) Log.Info($"[Portrait] swap {kv.Key.name}: {kv.Value}/300 frames");
            swapCount.Clear();
        }

        if (++cleanupCounter > 100) {
            renderers.RemoveWhere(r => r == null);
            patched.RemoveWhere(r => r == null);
            cleanupCounter = 0;
        }

        foreach (var r in renderers) {
            if (r == null) continue;
            var sp = r.sprite;
            if (sp == null) continue;

            if (!info.TryGetValue(sp, out var pi)) { pi = Resolve(sp); info[sp] = pi; }

            if (pi.ext != null) {
                // 模式 B：換成重建網格的 sprite (Animator 若換回原 sprite，這裡每幀再換一次)
                r.sprite = pi.ext;
                sp = pi.ext;
                swapCount[r] = swapCount.TryGetValue(r, out var sc) ? sc + 1 : 1;
                if (skinLogged.Add(r)) skinCheck[r] = Time.frameCount + 3;
            } else if (pi.tex != null && sp.packed && drawn.Add(sp)) {
                // 模式 A：畫進圖集 RT
                try { DrawPart(sp, pi.tex); } catch (Exception ex) { Log.Warning($"[Portrait] draw {sp.name}: {ex.Message}"); }
            }

            if (skinCheck.TryGetValue(r, out var f) && Time.frameCount >= f) {
                skinCheck.Remove(r);
                var sk = r.GetComponent<SpriteSkin>();
                string valid = "none";
                if (sk != null) {
                    // isValid 在這個版本的套件裡不是 public，用反射讀
                    var pr = typeof(SpriteSkin).GetProperty("isValid",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    valid = pr != null ? "isValid=" + pr.GetValue(sk) : "isValid=?";
                }
                Log.Info($"[Portrait] {r.name}: ext sprite verts={sp.GetVertexCount()} SpriteSkin={valid}");
            }

            if (extToOrig.ContainsKey(sp) && Time.frameCount % 10 == 0) CheckSkin(r, sp);

            // 圖集有 RT 就每幀指過去 (Animator 換 sprite 會把 _MainTex 蓋回去)；模式 B 的 sprite 貼圖是自己的 PNG，不在 atlasRT 內，會被清掉 MPB
            var atlas = sp.texture;
            if (atlas != null && atlasRT.TryGetValue(atlas, out var rt)) {
                r.GetPropertyBlock(mpb);
                mpb.SetTexture("_MainTex", rt);
                r.SetPropertyBlock(mpb);
                patched.Add(r);
            } else if (patched.Remove(r)) {
                r.SetPropertyBlock(null);
            }
        }
    }

    // ───────────────────────── 掃描對話以外的立繪 (PhoneCall 等) ─────────────────────────

    private static string PathOf(Transform t) {
        var s = t.name;
        while (t.parent != null) { t = t.parent; s = t.name + "/" + s; }
        return s;
    }

    private static void LogUnprovided(string kind, Transform t, Sprite sp) {
        if (!sp.packed || sp.texture == null || sp.texture.name.IndexOf("Portrait", StringComparison.OrdinalIgnoreCase) < 0) return;
        var name = CleanName(sp.name);
        if (loggedExtra.Add(name))
            Log.Info($"[Portrait] 掃描: {kind} {PathOf(t)} 使用 {name} (rect {sp.rect.width}x{sp.rect.height}，未提供圖片)");
    }

    /// <summary>
    /// 場景中任何 SpriteRenderer / UI Image，只要用的 sprite 名稱和你資料夾裡的 PNG 同名就會被替換。
    /// SpriteRenderer → 走原本的流程 (模式 A/B)；UI Image → 換成 PNG 做的 Sprite，大圖會連同 RectTransform 一起向四周擴張。
    /// </summary>
    private static void ScanExtras() {
        try {
            foreach (var sr in UnityEngine.Object.FindObjectsOfType<SpriteRenderer>()) {
                if (sr == null || renderers.Contains(sr)) continue;
                var sp = sr.sprite;
                if (sp == null || extToOrig.ContainsKey(sp)) continue;
                var name = CleanName(sp.name);
                if (textures.ContainsKey(name)) {
                    renderers.Add(sr);
                    Log.Info($"[Portrait] 掃描到 SpriteRenderer {PathOf(sr.transform)} 使用 {name} → 加入替換");
                } else LogUnprovided("SpriteRenderer", sr.transform, sp);
            }
            foreach (var img in UnityEngine.Object.FindObjectsOfType<UIImage>()) {
                if (img == null) continue;
                var sp = img.sprite;
                if (sp == null || imgSprites.Contains(sp)) continue;
                var name = CleanName(sp.name);
                if (textures.TryGetValue(name, out var tex)) ReplaceImage(img, sp, tex, name);
                else LogUnprovided("Image", img.transform, sp);
            }
        } catch (Exception ex) {
            Log.Warning($"[Portrait] ScanExtras: {ex.Message}");
        }
    }

    private static void ReplaceImage(UIImage img, Sprite sp, Texture2D tex, string name) {
        float s = partScale.TryGetValue(name, out var ps) ? ps : globalScale;
        var rect = sp.rect;
        float padX = (tex.width - rect.width * s) * 0.5f;
        float padY = (tex.height - rect.height * s) * 0.5f;
        var rt = img.rectTransform;

        if (imgState.TryGetValue(img, out var st)) { // 遊戲把 sprite 換回原圖時：先還原再重算，避免重複擴張
            rt.offsetMin = st.min; rt.offsetMax = st.max; st.orig = sp;
        } else {
            imgState[img] = new ImgState { orig = sp, min = rt.offsetMin, max = rt.offsetMax };
        }

        bool ext = (padX > 0.5f || padY > 0.5f) && padX >= -0.5f && padY >= -0.5f;
        if (ext && rt.rect.width > 0 && rt.rect.height > 0 && rect.width > 0 && rect.height > 0) {
            // 本地單位 / 原圖像素
            float kx = rt.rect.width / rect.width, ky = rt.rect.height / rect.height;
            var pad = new Vector2(padX / s * kx, padY / s * ky);
            rt.offsetMin -= pad;
            rt.offsetMax += pad;
        }

        if (!imgSpriteCache.TryGetValue(name, out var ns) || ns == null) {
            ns = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f),
                sp.pixelsPerUnit * s, 0, SpriteMeshType.FullRect);
            ns.name = sp.name;
            imgSpriteCache[name] = ns;
            imgSprites.Add(ns);
        }
        img.sprite = ns;
        Log.Info($"[Portrait] Image {PathOf(img.transform)}: {name} 已替換 (PNG {tex.width}x{tex.height}, 原圖 {rect.width}x{rect.height}{(ext ? $", 擴張 {padX:F0},{padY:F0}px" : "")})");
    }

    // ───────────────────────── 匯出原圖 ─────────────────────────

    /// <summary>
    /// 把「目前已載入」的立繪圖集 (名稱含 Portrait) 裡每個 Sprite，依原 rect 大小切成 PNG 輸出，檔名 = Sprite 名稱。
    /// 輸出位置：BepInEx/config/CustomSols/_PortraitDump/Portrait_xxx/Yi_Body.png ...
    /// 在對話畫面按 Ctrl+Shift+P (Runner 內)。拿到的圖尺寸就是各部件的原始尺寸，可直接改圖或擴展畫布。
    /// </summary>
    public static void DumpAll() {
        try {
            var root = Path.Combine(Paths.ConfigPath, "CustomSols", "_PortraitDump");
            var byAtlas = new Dictionary<Texture, List<Sprite>>();
            // 已註冊的對話角色 (例如 YiGong) 用的圖集，名稱不一定含 Portrait，所以直接從它們目前的 sprite 找圖集
            var wanted = new HashSet<Texture>();
            foreach (var r in renderers) {
                if (r == null || r.sprite == null) continue;
                var cur = extToOrig.TryGetValue(r.sprite, out var o) ? o : r.sprite;
                if (cur.packed && cur.texture != null) wanted.Add(cur.texture);
            }
            foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>()) {
                if (sp == null || !sp.packed || extToOrig.ContainsKey(sp)) continue;
                var tex = sp.texture;
                if (tex == null) continue;
                if (!wanted.Contains(tex) && tex.name.IndexOf("Portrait", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (!byAtlas.TryGetValue(tex, out var list)) byAtlas[tex] = list = new List<Sprite>();
                list.Add(sp);
            }
            if (byAtlas.Count == 0) { Log.Warning("[Portrait] 匯出：找不到已載入的立繪圖集，請在對話畫面中按下快捷鍵"); return; }

            int total = 0;
            foreach (var kv in byAtlas) {
                var atlas = kv.Key;
                var m = Regex.Match(atlas.name, @"Portrait_[A-Za-z0-9]+");
                string fname0;
                if (m.Success) fname0 = m.Value;
                else {
                    // 例如 sactx-0-2048x2048-DXT5|BC3-XXXX_master_atlas-abc123 → Portrait_XXXX
                    var nm = Regex.Replace(atlas.name, @"^sactx-\d+-\d+x\d+-[^-]*-", "");
                    nm = Regex.Replace(nm, @"(_master_atlas)?-[0-9a-fA-F]{6,}$", "");
                    foreach (var c in Path.GetInvalidFileNameChars()) nm = nm.Replace(c, '_');
                    fname0 = "Portrait_" + nm;
                }
                var folder = Path.Combine(root, fname0);
                Directory.CreateDirectory(folder);

                var prev = RenderTexture.active;
                var rt = RenderTexture.GetTemporary(atlas.width, atlas.height, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(atlas, rt);
                RenderTexture.active = rt;
                foreach (var sp in kv.Value) {
                    var tr = sp.textureRect;
                    int w = Mathf.RoundToInt(tr.width), h = Mathf.RoundToInt(tr.height);
                    if (w <= 0 || h <= 0) continue;
                    var t = new Texture2D(w, h, TextureFormat.RGBA32, false);
                    t.ReadPixels(new Rect(tr.x, tr.y, w, h), 0, 0);
                    t.Apply(false);
                    // 圖集是「緊密打包」，矩形範圍內會夾到鄰近部件的像素 → 依這個 sprite 自己的網格遮罩，範圍外清成透明
                    var mask = BuildMask(sp, w, h, 1);
                    GetFlip(sp, out var fx, out var fy);
                    if (mask != null || fx || fy) {
                        var px = t.GetPixels32();
                        if (mask != null) for (int i = 0; i < px.Length; i++) if (!mask[i]) px[i] = default;
                        // 圖集裡有些部件是「翻轉」後才打包的，匯出時翻回正向 (PNG = 遊戲裡看到的方向)
                        if (fx || fy) FlipPixels(px, w, h, fx, fy);
                        t.SetPixels32(px);
                        t.Apply(false);
                    }
                    var fname = CleanName(sp.name);
                    foreach (var c in Path.GetInvalidFileNameChars()) fname = fname.Replace(c, '_');
                    // Portrait_YiGong_Body → Portrait_YiGong/；Portrait_YiGongLose_Body → Portrait_YiGongLose/；其他沿用圖集名稱
                    var dir = folder;
                    var pm = Regex.Match(CleanName(sp.name), @"^(Portrait_[A-Za-z0-9]+)_");
                    if (pm.Success) { dir = Path.Combine(root, pm.Groups[1].Value); Directory.CreateDirectory(dir); }
                    File.WriteAllBytes(Path.Combine(dir, fname + ".png"), t.EncodeToPNG());
                    UnityEngine.Object.Destroy(t);
                    total++;
                }
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                Log.Info($"[Portrait] 匯出 {kv.Value.Count} 張 -> {folder}");
            }
            Log.Info($"[Portrait] 匯出完成，共 {total} 張，位置：{root}");
        } catch (Exception ex) {
            Log.Error($"[Portrait] DumpAll failed: {ex}");
        }
    }

    // ───────────────────────── 判斷模式 ─────────────────────────

    private static PartInfo Resolve(Sprite sp) {
        if (extToOrig.ContainsKey(sp)) return None;            // 我們自己建立的
        var name = CleanName(sp.name);
        if (!textures.TryGetValue(name, out var tex)) {
            // 讓你知道遊戲實際用到哪些 sprite 名稱 (例如表情切換後的眼睛)，每個 sprite 只印一次
            Log.Info($"[Portrait] 未提供圖片: {name} (rect {sp.rect.width}x{sp.rect.height})");
            return None;
        }

        float s = partScale.TryGetValue(name, out var ps) ? ps : globalScale;
        var rect = sp.rect;
        float padX = (tex.width - rect.width * s) * 0.5f;
        float padY = (tex.height - rect.height * s) * 0.5f;
        if (sp.packingRotation != SpritePackingRotation.None)
            Log.Info($"[Portrait] {name}: 圖集內是翻轉打包 (packingRotation={sp.packingRotation})，匯出/貼圖時會自動翻回正向");

        if (padX > 0.5f || padY > 0.5f) {
            if (padX >= -0.5f && padY >= -0.5f) {
                var ext = BuildExtended(sp, tex, s, name);
                if (ext != null) {
                    extToOrig[ext] = sp;
                    Log.Info($"[Portrait] {name}: extended canvas {tex.width}x{tex.height} (pad {padX:F1},{padY:F1}px, scale {s})");
                    return new PartInfo { ext = ext };
                }
            } else {
                Log.Warning($"[Portrait] {name}: PNG {tex.width}x{tex.height} 有一邊比 原圖×scale ({rect.width * s}x{rect.height * s}) 小，無法擴展，改用拉伸");
            }
        } else if (padX < -0.5f || padY < -0.5f) {
            Log.Warning($"[Portrait] {name}: PNG {tex.width}x{tex.height} 小於 原圖×scale ({rect.width * s}x{rect.height * s})，會被拉伸");
        }
        return new PartInfo { tex = tex };
    }

    // ───────────────────────── 模式 A：圖集 RT ─────────────────────────

    private static RenderTexture GetAtlasRT(Texture atlas) {
        if (atlasRT.TryGetValue(atlas, out var rt) && rt != null) return rt;

        rt = new RenderTexture(atlas.width * globalScale, atlas.height * globalScale, 0, RenderTextureFormat.ARGB32) {
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            name = "PortraitAtlas_" + atlas.name
        };
        rt.Create();

        var prev = RenderTexture.active;
        Graphics.Blit(atlas, rt);
        RenderTexture.active = prev;

        atlasRT[atlas] = rt;
        Log.Info($"[Portrait] atlas RT {rt.width}x{rt.height} for {atlas.name}");
        return rt;
    }

    private static void DrawPart(Sprite sp, Texture2D part) {
        var rt = GetAtlasRT(sp.texture);
        var tr = sp.textureRect;
        int k = globalScale;
        int x = Mathf.RoundToInt(tr.x * k), y = Mathf.RoundToInt(tr.y * k);
        int w = Mathf.RoundToInt(tr.width * k), h = Mathf.RoundToInt(tr.height * k);

        var prev = RenderTexture.active;
        var tmp = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(part, tmp);

        // 圖集是緊密打包：這個 sprite 的矩形範圍內可能夾著鄰近部件的像素。
        // 只覆蓋「自己網格範圍內」的像素，範圍外保留圖集原本的內容 (否則乾淨的 PNG 會把鄰居蓋成透明)。
        var mask = BuildMask(sp, w, h, k);
        GetFlip(sp, out var fx, out var fy);
        if (mask == null && (fx || fy)) { mask = new bool[w * h]; Array.Fill(mask, true); }
        if (mask != null) {
            var tp = new Texture2D(w, h, TextureFormat.RGBA32, false);
            RenderTexture.active = tmp;
            tp.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            var P = tp.GetPixels32();
            if (fx || fy) FlipPixels(P, w, h, fx, fy); // PNG 是正向，圖集裡這個部件是翻轉打包的 → 翻成圖集方向再貼

            var ta = new Texture2D(w, h, TextureFormat.RGBA32, false);
            RenderTexture.active = rt;
            ta.ReadPixels(new Rect(x, y, w, h), 0, 0);
            var A = ta.GetPixels32();

            for (int i = 0; i < A.Length; i++) if (mask[i]) A[i] = P[i];
            ta.SetPixels32(A);
            ta.Apply(false);
            Graphics.Blit(ta, tmp);
            UnityEngine.Object.Destroy(tp);
            UnityEngine.Object.Destroy(ta);
        }
        Graphics.CopyTexture(tmp, 0, 0, 0, 0, w, h, rt, 0, 0, x, y);
        RenderTexture.ReleaseTemporary(tmp);
        RenderTexture.active = prev;

        Log.Info($"[Portrait] drew {sp.name} -> ({x},{y}) {w}x{h}");
    }

    private static readonly HashSet<string> loggedRot = new();

    /// <summary>圖集打包時這個 sprite 是否被翻轉過 (Allow Rotation)。回傳 true = 圖集裡的像素和「正向」左右/上下相反</summary>
    private static void GetFlip(Sprite sp, out bool fx, out bool fy) {
        fx = fy = false;
        switch (sp.packingRotation) {
            case SpritePackingRotation.None: break;
            case SpritePackingRotation.FlipHorizontal: fx = true; break;
            case SpritePackingRotation.FlipVertical: fy = true; break;
            case SpritePackingRotation.Rotate180: fx = fy = true; break;
            default:
                if (loggedRot.Add(sp.name)) Log.Warning($"[Portrait] {sp.name}: packingRotation={sp.packingRotation} 尚未支援 (90 度旋轉)，方向可能不對");
                break;
        }
    }

    private static void FlipPixels(Color32[] px, int w, int h, bool fx, bool fy) {
        if (fx) for (int y = 0; y < h; y++) Array.Reverse(px, y * w, w);
        if (fy) for (int y = 0; y < h / 2; y++) {
                int a = y * w, b = (h - 1 - y) * w;
                for (int x = 0; x < w; x++) { var tmp = px[a + x]; px[a + x] = px[b + x]; px[b + x] = tmp; }
            }
    }

    /// <summary>
    /// 這個 sprite 的網格 (三角形) 在 textureRect 內覆蓋到的像素 (座標原點 = textureRect 左下角，k = 圖集縮放倍率)。
    /// 邊緣放寬 0.75px 以保留抗鋸齒。回傳 null = 取不到網格，呼叫端改用整個矩形。
    /// </summary>
    private static bool[]? BuildMask(Sprite sp, int w, int h, int k) {
        try {
            var uv = sp.uv; var tri = sp.triangles; var atlas = sp.texture;
            if (uv == null || uv.Length == 0 || tri == null || tri.Length < 3 || atlas == null) return null;
            var tr = sp.textureRect;
            var pts = new Vector2[uv.Length];
            for (int i = 0; i < uv.Length; i++)
                pts[i] = new Vector2((uv[i].x * atlas.width - tr.x) * k, (uv[i].y * atlas.height - tr.y) * k);

            var m = new bool[w * h];
            const float tol = 0.75f;
            for (int t = 0; t + 2 < tri.Length; t += 3) {
                Vector2 a = pts[tri[t]], b = pts[tri[t + 1]], c = pts[tri[t + 2]];
                float area = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
                if (Mathf.Abs(area) < 1e-6f) continue;
                float sg = area > 0 ? 1f : -1f;
                float lab = Mathf.Max((b - a).magnitude, 1e-6f), lbc = Mathf.Max((c - b).magnitude, 1e-6f), lca = Mathf.Max((a - c).magnitude, 1e-6f);
                int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, Mathf.Min(b.x, c.x)) - 1));
                int x1 = Mathf.Min(w - 1, Mathf.CeilToInt(Mathf.Max(a.x, Mathf.Max(b.x, c.x)) + 1));
                int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, Mathf.Min(b.y, c.y)) - 1));
                int y1 = Mathf.Min(h - 1, Mathf.CeilToInt(Mathf.Max(a.y, Mathf.Max(b.y, c.y)) + 1));
                for (int y = y0; y <= y1; y++) {
                    for (int x = x0; x <= x1; x++) {
                        float px = x + 0.5f, py = y + 0.5f;
                        float d0 = sg * ((b.x - a.x) * (py - a.y) - (b.y - a.y) * (px - a.x)) / lab;
                        float d1 = sg * ((c.x - b.x) * (py - b.y) - (c.y - b.y) * (px - b.x)) / lbc;
                        float d2 = sg * ((a.x - c.x) * (py - c.y) - (a.y - c.y) * (px - c.x)) / lca;
                        if (d0 >= -tol && d1 >= -tol && d2 >= -tol) m[y * w + x] = true;
                    }
                }
            }
            return m;
        } catch (Exception ex) {
            Log.Warning($"[Portrait] BuildMask {sp.name}: {ex.Message}");
            return null;
        }
    }

    // ───────────────────────── 模式 B：擴展畫布 ─────────────────────────

    private static Sprite? BuildExtended(Sprite orig, Texture2D tex, float s, string name) {
        try {
            var rect = orig.rect;
            float padL = (tex.width - rect.width * s) * 0.5f;
            float padB = (tex.height - rect.height * s) * 0.5f;
            float ppu = orig.pixelsPerUnit * s;
            // 原 pivot 在新畫布上的像素位置 (原圖置中，所以位置不變)
            var pivotPx = new Vector2(orig.pivot.x * s + padL, orig.pivot.y * s + padB);

            var ext = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height),
                new Vector2(pivotPx.x / tex.width, pivotPx.y / tex.height), ppu, 0, SpriteMeshType.FullRect);
            ext.name = name;

            // 原網格 + 骨骼權重
            var ov = orig.vertices;
            var ot = orig.triangles;
            BoneWeight[]? ow = null;
            var slice = orig.GetVertexAttribute<BoneWeight>(VertexAttribute.BlendWeight);
            if (slice.Length > 0 && slice.Length == ov.Length) ow = slice.ToArray();

            if (ow == null) {
                Log.Info($"[Portrait] {name}: 原 sprite 沒有骨骼權重，使用普通四邊形");
                return ext; // 沒有骨架的部件：FullRect 四邊形就夠了
            }

            // 新網格：覆蓋整個畫布的格狀網格 (座標：相對 pivot，單位 = 遊戲單位)
            float x0 = -pivotPx.x / ppu, y0 = -pivotPx.y / ppu;
            float wU = tex.width / ppu, hU = tex.height / ppu;
            float cell = CellUnits;
            int nx, ny;
            while (true) {
                nx = Mathf.Max(1, Mathf.CeilToInt(wU / cell));
                ny = Mathf.Max(1, Mathf.CeilToInt(hU / cell));
                if ((nx + 1) * (ny + 1) <= 60000) break;
                cell *= 1.5f;
            }

            int vc = (nx + 1) * (ny + 1);
            var pos = new Vector3[vc];
            var uv = new Vector2[vc];
            var wts = new BoneWeight[vc];
            for (int iy = 0; iy <= ny; iy++) {
                for (int ix = 0; ix <= nx; ix++) {
                    int i = iy * (nx + 1) + ix;
                    float px = x0 + wU * ix / nx, py = y0 + hU * iy / ny;
                    pos[i] = new Vector3(px, py, 0);
                    uv[i] = new Vector2((px * ppu + pivotPx.x) / tex.width, (py * ppu + pivotPx.y) / tex.height);
                    // 權重要用「原圖座標系」查詢：新單位和原單位是同一個世界單位，所以直接用 px,py
                    wts[i] = SampleWeight(new Vector2(px, py), ov, ot, ow);
                }
            }

            // 診斷：骨骼索引範圍、原網格範圍
            int maxBone = 0; float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            foreach (var bw in wts) maxBone = Mathf.Max(maxBone, bw.boneIndex0, bw.boneIndex1, bw.boneIndex2, bw.boneIndex3);
            foreach (var v in ov) { minX = Mathf.Min(minX, v.x); maxX = Mathf.Max(maxX, v.x); minY = Mathf.Min(minY, v.y); maxY = Mathf.Max(maxY, v.y); }
            Log.Info($"[Portrait] {name}: origVerts={ov.Length} tris={ot.Length / 3} origBounds=({minX:F1},{minY:F1})-({maxX:F1},{maxY:F1}) maxBoneIdx={maxBone} newBounds=({x0:F1},{y0:F1})-({x0 + wU:F1},{y0 + hU:F1}) pivotPx={pivotPx} orig.pivot={orig.pivot} rect={rect}");

            var idx = new ushort[nx * ny * 6];
            int t = 0;
            for (int iy = 0; iy < ny; iy++) {
                for (int ix = 0; ix < nx; ix++) {
                    int i0 = iy * (nx + 1) + ix, i1 = i0 + 1, i2 = i0 + nx + 1, i3 = i2 + 1;
                    idx[t++] = (ushort)i0; idx[t++] = (ushort)i2; idx[t++] = (ushort)i1;
                    idx[t++] = (ushort)i1; idx[t++] = (ushort)i2; idx[t++] = (ushort)i3;
                }
            }

            ext.SetVertexCount(vc);
            using (var a = new NativeArray<Vector3>(pos, Allocator.Temp)) ext.SetVertexAttribute(VertexAttribute.Position, a);
            using (var a = new NativeArray<Vector2>(uv, Allocator.Temp)) ext.SetVertexAttribute(VertexAttribute.TexCoord0, a);
            using (var a = new NativeArray<ushort>(idx, Allocator.Temp)) ext.SetIndices(a);
            ext.SetBindPoses(orig.GetBindPoses());
            using (var a = new NativeArray<BoneWeight>(wts, Allocator.Temp)) ext.SetVertexAttribute(VertexAttribute.BlendWeight, a);

            Log.Info($"[Portrait] {name}: rebuilt mesh {nx}x{ny} cells, {vc} verts, bones={orig.GetBindPoses().Length}");
            return ext;
        } catch (Exception ex) {
            Log.Error($"[Portrait] BuildExtended {name} failed: {ex}");
            return null;
        }
    }

    /// <summary>在原網格上找離 p 最近的三角形，內插 (範圍外取最近邊緣) 骨骼權重</summary>
    private static BoneWeight SampleWeight(Vector2 p, Vector2[] ov, ushort[] ot, BoneWeight[] ow) {
        float best = float.MaxValue;
        int bi = 0; float bu = 1, bv = 0, bw = 0;
        for (int t = 0; t + 2 < ot.Length; t += 3) {
            Vector2 a = ov[ot[t]], b = ov[ot[t + 1]], c = ov[ot[t + 2]];
            var bc = ClosestBary(p, a, b, c);
            var q = a * bc.x + b * bc.y + c * bc.z;
            float d2 = (p - q).sqrMagnitude;
            if (d2 < best) { best = d2; bi = t; bu = bc.x; bv = bc.y; bw = bc.z; }
        }
        return Blend(ow[ot[bi]], ow[ot[bi + 1]], ow[ot[bi + 2]], bu, bv, bw);
    }

    /// <summary>回傳 p 在三角形 abc 上最近點的重心座標 (u,v,w)</summary>
    private static Vector3 ClosestBary(Vector2 p, Vector2 a, Vector2 b, Vector2 c) {
        Vector2 ab = b - a, ac = c - a, ap = p - a;
        float d1 = Vector2.Dot(ab, ap), d2 = Vector2.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return new Vector3(1, 0, 0);
        Vector2 bp = p - b;
        float d3 = Vector2.Dot(ab, bp), d4 = Vector2.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return new Vector3(0, 1, 0);
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) { float vv = d1 / (d1 - d3); return new Vector3(1 - vv, vv, 0); }
        Vector2 cp = p - c;
        float d5 = Vector2.Dot(ab, cp), d6 = Vector2.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return new Vector3(0, 0, 1);
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) { float ww = d2 / (d2 - d6); return new Vector3(1 - ww, 0, ww); }
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0) { float ww = (d4 - d3) / ((d4 - d3) + (d5 - d6)); return new Vector3(0, 1 - ww, ww); }
        float sum = va + vb + vc;
        if (Mathf.Abs(sum) < 1e-12f) return new Vector3(1, 0, 0); // 退化三角形
        float denom = 1f / sum;
        float v2 = vb * denom, w2 = vc * denom;
        return new Vector3(1f - v2 - w2, v2, w2);
    }

    private static readonly int[] _bi = new int[12];
    private static readonly float[] _bw = new float[12];

    private static BoneWeight Blend(BoneWeight A, BoneWeight B, BoneWeight C, float u, float v, float w) {
        int n = 0;
        Add(A, u, ref n); Add(B, v, ref n); Add(C, w, ref n);

        var res = new BoneWeight();
        float sum = 0;
        for (int k = 0; k < 4; k++) {
            int m = -1; float mv = 0;
            for (int i = 0; i < n; i++) if (_bw[i] > mv) { mv = _bw[i]; m = i; }
            int bone = m >= 0 ? _bi[m] : 0;
            float wt = m >= 0 ? _bw[m] : 0;
            if (m >= 0) _bw[m] = -1;
            sum += wt;
            switch (k) {
                case 0: res.boneIndex0 = bone; res.weight0 = wt; break;
                case 1: res.boneIndex1 = bone; res.weight1 = wt; break;
                case 2: res.boneIndex2 = bone; res.weight2 = wt; break;
                default: res.boneIndex3 = bone; res.weight3 = wt; break;
            }
        }
        if (sum <= 1e-6f) { res.boneIndex0 = A.boneIndex0; res.weight0 = 1; return res; }
        res.weight0 /= sum; res.weight1 /= sum; res.weight2 /= sum; res.weight3 /= sum;
        return res;

        static void Add(BoneWeight x, float f, ref int count) {
            Acc(x.boneIndex0, x.weight0 * f, ref count);
            Acc(x.boneIndex1, x.weight1 * f, ref count);
            Acc(x.boneIndex2, x.weight2 * f, ref count);
            Acc(x.boneIndex3, x.weight3 * f, ref count);
        }
        static void Acc(int bone, float wt, ref int count) {
            if (wt <= 0) return;
            for (int i = 0; i < count; i++) if (_bi[i] == bone) { _bw[i] += wt; return; }
            _bi[count] = bone; _bw[count] = wt; count++;
        }
    }

    private static string CleanName(string n) =>
        n.EndsWith("(Clone)", StringComparison.Ordinal) ? n.Substring(0, n.Length - 7).TrimEnd() : n;
}

/// <summary>在 LateUpdate 裡最早執行，確保趕在 SpriteSkin 變形計算之前把 sprite 換好</summary>
[DefaultExecutionOrder(-32000)]
internal class PortraitSkinRunner : MonoBehaviour {
    private void LateUpdate() {
        PortraitSkin.Run();
        try {
            if (Input.GetKey(KeyCode.LeftControl) && Input.GetKey(KeyCode.LeftShift) && Input.GetKeyDown(KeyCode.P))
                PortraitSkin.DumpAll();
        } catch { /* 遊戲若停用舊版 Input 就忽略 */ }
    }
}