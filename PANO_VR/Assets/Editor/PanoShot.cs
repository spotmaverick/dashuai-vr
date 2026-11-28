using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using UnityEditor;
using UnityEngine;

namespace Pano.EditorTools
{
    /// <summary>
    /// 离屏预览：不起播放模式，直接用相机把画廊 / 全景渲到 RenderTexture 存 PNG。
    ///
    /// 这是没有头显时唯一能在上机前确认「纹理方向、接缝、字号、卡片间距、中文字形」
    /// 都对的办法。G2 上没有 adb、没有 logcat，一次打错方向就要重来一轮装机，
    /// 所以宁可在 Mac 上多渲几张。
    ///
    /// 用 WebClient 同步下载：批量模式没有 PlayerLoop，协程根本不会推进。
    /// </summary>
    public static class PanoShot
    {
        const string OutDir = "Screenshots";
        const int W = 1600;
        const int H = 1000;

        [MenuItem("大帅VR/④ 离屏预览截图", false, 4)]
        public static void Shoot()
        {
            Directory.CreateDirectory(OutDir);

            var manifest = DownloadManifest(PanoApp.DefaultBase);
            if (manifest == null) { Debug.LogError("[PANO] 拿不到 manifest"); return; }

            var items = PanoModel.Build(manifest, PanoApp.DefaultBase);
            Debug.Log("[PANO] 预览场景数 " + items.Count + " · " + Ui.ShaderStatus
                      + " · 字体:" + (Ui.FontLoaded ? "ok" : "缺"));

            var rig = new GameObject("ShotRig").transform;
            rig.position = new Vector3(0f, 1.6f, 0f);

            var cam = BuildCamera(rig);
            var gallery = new GameObject("Gallery").AddComponent<Gallery>();
            gallery.transform.SetParent(rig, false);
            gallery.Build(rig, cam);

            // 前 8 张的缩略图同步灌进去，走的是和运行时同一条降采样路径
            for (int i = 0; i < Mathf.Min(Gallery.PageSize, items.Count); i++)
            {
                var bytes = DownloadBytes(items[i].ThumbUrl);
                if (bytes == null) continue;
                var t = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (t.LoadImage(bytes)) gallery.InjectThumb(items[i].Slug, t);
            }
            gallery.SetItems(items);
            gallery.SetVisible(true);

            var overlay = Overlay.Create(cam.transform, cam);
            gallery.SetStatus("SRV 192.168.1.21:8000 · " + items.Count + " 张 · 8K · 60fps · XR:off · pose=off · "
                              + Ui.ShaderStatus + " · 字体:" + (Ui.FontLoaded ? "ok" : "缺") + " · 贴图:—");
            Render(cam, "gallery");

            // ---- 全景：挑一张有明确左右地标的
            int pick = IndexOf(items, "bund");
            if (pick < 0) pick = 0;
            var item = items[pick];
            int tier = item.PickTier(8192, 200L * 1024 * 1024);   // 和 App 默认档位一致
            var panoBytes = DownloadBytes(item.TierUrl[Mathf.Max(tier, 0)]);
            if (panoBytes == null) { Debug.LogError("[PANO] 拿不到全景图"); return; }

            var pano = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!pano.LoadImage(panoBytes)) { Debug.LogError("[PANO] 全景解码失败"); return; }
            pano.wrapModeU = TextureWrapMode.Repeat;
            pano.wrapModeV = TextureWrapMode.Clamp;
            pano.filterMode = FilterMode.Bilinear;
            Debug.Log("[PANO] 全景 " + pano.width + "×" + pano.height + " " + item.Title);

            gallery.SetVisible(false);
            overlay.HideLoading();

            var viewer = new GameObject("Viewer").AddComponent<Viewer>();
            viewer.transform.SetParent(rig, false);
            viewer.Build(rig, cam);
            viewer.Show(pano);

            Render(cam, "viewer_front");

            // 转 90° / 180°：检查接缝、镜像和「转头画面跟着动」。
            // 注意这里不能再调 Show() —— 它会按当前朝向重算 _Rotation 把图转回来，
            // 渲染出来又变成同一张，等于什么都没验。
            cam.transform.localRotation = Quaternion.Euler(0f, 90f, 0f);
            Render(cam, "viewer_right90");

            cam.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            Render(cam, "viewer_back180");

            cam.transform.localRotation = Quaternion.Euler(0f, 0f, 0f);

            // 只销毁根节点：画廊、相机、覆盖层都在 rig 下面，重复销毁会打到已析构的对象
            UnityEngine.Object.DestroyImmediate(rig.gameObject);
            Debug.Log("[PANO] 预览完成 -> " + Path.GetFullPath(OutDir));
        }

        static int IndexOf(List<PanoItem> items, string slug)
        {
            for (int i = 0; i < items.Count; i++) if (items[i].Slug == slug) return i;
            return -1;
        }

        static Camera BuildCamera(Transform rig)
        {
            var go = new GameObject("ShotCam");
            go.transform.SetParent(rig, false);
            var cam = go.AddComponent<Camera>();
            cam.fieldOfView = 70f;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 420f;        // 球半径 240，必须能看穿整个球面
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Ui.Ink;
            return cam;
        }

        static void Render(Camera cam, string name)
        {
            Canvas.ForceUpdateCanvases();

            var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32);
            rt.antiAliasing = 1;
            rt.Create();

            var prev = cam.targetTexture;
            cam.targetTexture = rt;
            cam.Render();
            cam.targetTexture = prev;

            var prevActive = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
            tex.Apply(false, false);   // 要 EncodeToPNG，不能设成 non-readable
            RenderTexture.active = prevActive;

            File.WriteAllBytes(Path.Combine(OutDir, name + ".png"), tex.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(tex);
            rt.Release();
            UnityEngine.Object.DestroyImmediate(rt);

            Debug.Log("[PANO] 截图 " + name);
        }

        static PanoManifest DownloadManifest(string baseUrl)
        {
            try
            {
                var bytes = DownloadBytes(baseUrl + "manifest.json");
                if (bytes == null) return null;
                return JsonUtility.FromJson<PanoManifest>(System.Text.Encoding.UTF8.GetString(bytes));
            }
            catch (Exception e)
            {
                Debug.LogError("[PANO] manifest 读取失败：" + e.Message);
                return null;
            }
        }

        static byte[] DownloadBytes(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            try
            {
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "PanoShot/1.0");
                    return wc.DownloadData(url);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PANO] 下载失败 " + url + " · " + e.Message);
                return null;
            }
        }
    }
}
