using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace Pano
{
    /// <summary>
    /// 720yun 上的一个场景（等价于一个「作品里的一全景」）。
    ///
    /// 数据来源是页面里内嵌的那段 krpano XML：
    ///   &lt;scene name="s_28628120" pano_id="18407562" scene_id="28628120"&gt;
    ///     &lt;preview url="%$cdnDomain92%/.../imgs/preview.jpg"/&gt;
    ///     &lt;image type="CUBE" multires="true" tilesize="512" ...&gt;
    ///       &lt;level tiledimagewidth="3200" tiledimageheight="3200"&gt;
    ///         &lt;cube url="%$cdnDomain92%/.../imgs/%s/l3/%v/l3_%s_%v_%h.jpg"/&gt;
    ///       &lt;/level&gt;
    ///       ...
    ///     &lt;/image&gt;
    ///     &lt;image if="webvr.isenabled OR !device.desktop"&gt;
    ///       &lt;cube url="%$cdnDomain92%/.../imgs/mobile_%s.jpg"/&gt;
    ///     &lt;/image&gt;
    ///   &lt;/scene&gt;
    ///
    /// 【切片 URL 的形状】（实测两个站点并存，必须两种都试）
    ///   {base}/{face}/{level}/{行}/{level}_{face}_{行}_{列}.jpg
    ///   face = f/l/r/b/u/d，行列从 1 开始。行号同时出现在目录名和文件名里，
    ///   对不上就是 404。补零规则不统一：有的站点是 l3_f_1_1.jpg，有的要 l3_f_01_01.jpg。
    /// </summary>
    public class YunScene
    {
        public string Title;
        public string Group;
        public string Base;        // https://ssl-panoimg92.720static.com/resource/.../imgs
        public int FaceSize;       // 一个面的边长（像素）
        public int Level;          // 1..6，对应 l1..l6
        public string PreviewUrl;  // 缩略图
        public string MobileBase;  // 单层六面的 base（mobile_%s.jpg），抓不到切片时的退路

        /// <summary>
        /// slug 的去重后缀。同一个作品里两个场景可能重名，
        /// 批量导入时按序号加一个 "_2" "_3"，免得后抓的覆盖先抓的。
        /// 单场景导入时为空，slug 跟以前完全一样。
        /// </summary>
        public string Suffix;
    }

    /// <summary>
    /// 720yun 抓取器。整条链路（取页面 → 解析 XML → 探网格 → 下切片 → 转等距柱状 → 存本地）
    /// 全部跑在头显上，不再依赖电脑上那个 Python 脚本。
    ///
    /// 【为什么要搬进 App】
    /// 原来的流程是「电脑上跑 batch_720yun.py → 图落在 Mac → App 通过 HTTP 去取」。
    /// 头显一旦离开那台电脑就什么都看不了。现在：链接粘进头显，图直接落在头显里。
    ///
    /// 【实测确认过的三件事】
    ///   1. 头显能直连外网（ping 8.8.8.8 零丢包，DNS 正常），不需要电脑中转；
    ///   2. CDN 对不存在的 key 会回 **200 + 一段 XML 错误体**，所以必须看文件头
    ///      （FF D8 开头、FF D9 结尾）才能判断切片到底存不存在；
    ///   3. 这台机器的下载通道很窄：十几条并发连接同时打出去会整片失败，
    ///      所以这里并发压在 3。
    /// </summary>
    public static class Yun720
    {
        public const string Site = "https://www.720yun.com";
        public const int Tile = 512;

        /// <summary>并发下载数。这台机器并发一高就整片失败，3 是实测能跑住的值。</summary>
        const int Concurrency = 3;

        /// <summary>
        /// 单块切片的边长上限。面图最终缩到这个尺寸再进 GPU 转换。
        ///
        /// 【为什么从 2048 提到 4096】
        /// 等距柱状的宽度 = 面宽 × 4。面宽 2048 → 输出 8192（8K），
        /// 面宽 4096 → 输出 16384（16K）。
        /// 720yun 的最高层实测能到 5376（实测过的一条作品），
        /// 所以 16K 是真能出得来的，不是纸面参数。
        ///
        /// 代价：六面纹理从 100 MB 涨到 402 MB。
        /// 转换过程已经改成**分带渲染**（见 CubeToEquirect），
        /// 峰值内存控制在 ~940 MB，8 GB 内存的 G2 扛得住。
        /// </summary>
        const int MaxFaceTex = 4096;

        /// <summary>等距柱状输出的最大宽度。16384 = 16K。</summary>
        const int MaxOutWidth = 16384;

        static readonly string[] Faces = { "f", "l", "r", "b", "u", "d" };

        // ------------------------------------------------------------ 链接

        /// <summary>
        /// 从用户粘进来的东西里认出 720yun 链接。
        /// 支持三种：完整 URL、去掉 https 的、只剩一串作品 ID。
        /// </summary>
        public static bool ParseLink(string input, out string kind, out string tid)
        {
            kind = null;
            tid = null;
            if (string.IsNullOrEmpty(input)) return false;

            string s = input.Trim().Replace("\n", " ").Replace("\r", " ");
            int i = s.IndexOf("720yun.com", StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                s = s.Substring(i + "720yun.com".Length);
                s = s.TrimStart('/', '.');
            }

            // /t/{id} 还是 /vr/{id}
            string lower = s.ToLowerInvariant();
            if (lower.StartsWith("t/")) { kind = "t"; s = s.Substring(2); }
            else if (lower.StartsWith("vr/")) { kind = "vr"; s = s.Substring(3); }

            // 去掉查询串和尾巴
            int q = s.IndexOfAny(new[] { '?', '#', ' ' });
            if (q >= 0) s = s.Substring(0, q);
            s = s.Trim('/');

            if (kind == null)
            {
                // 没带 /t/ 或 /vr/：只有一串 ID 就按 /t/ 试，稍后解析失败再回退
                if (s.Length == 0) return false;
                kind = "t";
            }

            tid = s;
            if (string.IsNullOrEmpty(tid)) { kind = null; return false; }
            return true;
        }

        public static string PageUrl(string kind, string tid)
        {
            return Site + "/" + kind + "/" + tid;
        }

        // ------------------------------------------------------------ 页面解析

        static readonly Regex ReScene = new Regex(@"<scene\b([^>]*)>(.*?)</scene>", RegexOptions.Singleline);
        static readonly Regex ReLevel = new Regex(@"<level\s+tiledimagewidth=""(\d+)""[^>]*>\s*<cube\s+url=""([^""]+)""",
                                                    RegexOptions.Singleline);
        static readonly Regex RePreview = new Regex(@"<preview\s+url=""([^""]+)""", RegexOptions.Singleline);
        static readonly Regex ReMobile = new Regex(@"<cube\s+url=""([^""]*mobile_%s\.jpg)""", RegexOptions.Singleline);
        static readonly Regex ReCdn = new Regex(@"cdnDomain(\d+)", RegexOptions.IgnoreCase);
        static readonly Regex ReTitle = new Regex(@"<title>(.*?)</title>", RegexOptions.Singleline);

        /// <summary>
        /// 从页面 HTML 里抽出场景清单。
        ///
        /// 720yun 的两种页面结构不一样：
        ///   /t/{id}  页面内嵌 krpano XML，层级和面宽都写在里面 —— 直接能读出来；
        ///   /vr/{id} 是作品集页，只有一个 window.json，场景列表和层级都要另外探测。
        /// 这里只处理 /t/ 那种（单场景链接最常见），/vr/ 会回退到 window.json 的场景索引。
        /// </summary>
        public static List<YunScene> ParseScenes(string html, string kind, string tid)
        {
            var list = new List<YunScene>();
            if (string.IsNullOrEmpty(html)) return list;

            string tourTitle = tid;
            var mt = ReTitle.Match(html);
            if (mt.Success)
            {
                string t = mt.Groups[1].Value;
                t = Regex.Replace(t, "\\s+", " ").Trim();
                if (t.Length > 0) tourTitle = t;
            }

            if (kind == "vr")
            {
                ParseVrWindow(html, tid, tourTitle, list);
                return list;
            }

            var matches = ReScene.Matches(html);
            for (int i = 0; i < matches.Count; i++)
            {
                string body = matches[i].Groups[2].Value;

                var lv = ReLevel.Matches(body);
                if (lv.Count == 0) continue;

                // 挑面宽最大的那一层
                int bestFace = 0, bestLevel = 0;
                string bestUrl = null;
                for (int k = 0; k < lv.Count; k++)
                {
                    int face = int.Parse(lv[k].Groups[1].Value);
                    string url = lv[k].Groups[2].Value;
                    int level = LevelOf(url);
                    if (face > bestFace) { bestFace = face; bestLevel = level; bestUrl = url; }
                }
                if (bestUrl == null || bestFace <= 0) continue;

                string cdn = null;
                var mc = ReCdn.Match(bestUrl);
                if (mc.Success) cdn = mc.Groups[1].Value;

                var s = new YunScene();
                // cube url 模板整条是「.../imgs/%s/l3/%v/l3_%s_%v_%h.jpg」，
                // 里面还带着占位符，不能直接当 base 用。base 取第一个 %s 之前的目录部分，
                // 剩下的 %s/%v/%h 由 TileUrl 自己填 —— 填完正好是
                //   {base}/{face}/{level}/{行}/{level}_{face}_{行}_{列}.jpg
                // （这个形状是实测出来的：目录里的行号必须和文件名里的行号一致，
                //   f/l3/6/l3_f_1_6.jpg 是 404，f/l3/1/l3_f_1_6.jpg 才是 200）
                s.Base = DirOf(ExpandCdn(bestUrl, cdn));
                s.FaceSize = bestFace;
                s.Level = bestLevel;
                s.Group = tourTitle;

                var mp = RePreview.Match(body);
                s.PreviewUrl = mp.Success ? ExpandCdn(mp.Groups[1].Value, cdn) : null;

                var mm = ReMobile.Match(body);
                s.MobileBase = mm.Success ? ExpandCdn(mm.Groups[1].Value, cdn) : null;

                // 场景名：优先用页面标题，再退到作品名
                s.Title = tourTitle;
                list.Add(s);
            }

            return list;
        }

        /// <summary>/vr/ 作品集页：window.json 指向场景索引。</summary>
        static void ParseVrWindow(string html, string tid, string tourTitle, List<YunScene> list)
        {
            var mw = Regex.Match(html, @"window\.json\s*=\s*""([^""]+)""");
            if (!mw.Success) return;

            // 这里只把作品集页的顶层信息记下来：场景路径要再发一次请求才能拿到，
            // 而 /vr/ 的层级本来也得探测，收益不大。先给上层一个明确的失败原因。
            Debug.Log("[Pano] /vr/ 作品集页暂不支持单场景导入：" + tid);
        }

        /// <summary>把 %$cdnDomainN% 换成真实域名，其余占位符原样留着（%s/%v/%h 后面自己填）。</summary>
        static string ExpandCdn(string url, string cdn)
        {
            if (string.IsNullOrEmpty(url)) return url;
            if (string.IsNullOrEmpty(cdn))
            {
                var mc = ReCdn.Match(url);
                if (mc.Success) cdn = mc.Groups[1].Value;
            }
            if (string.IsNullOrEmpty(cdn)) cdn = "1";
            return Regex.Replace(url, @"%\$cdnDomain\d+%", "https://ssl-panoimg" + cdn + ".720static.com");
        }

        /// <summary>取 cube url 模板里第一个占位符之前的目录部分。</summary>
        static string DirOf(string template)
        {
            if (string.IsNullOrEmpty(template)) return template;
            int i = template.IndexOf("%s", StringComparison.Ordinal);
            if (i < 0) return template;
            string d = template.Substring(0, i);
            while (d.EndsWith("/")) d = d.Substring(0, d.Length - 1);
            return d;
        }

        /// <summary>从 cube url 里认出层级（l3 → 3）。</summary>
        static int LevelOf(string url)
        {
            var m = Regex.Match(url, @"/l(\d+)/");
            return m.Success ? int.Parse(m.Groups[1].Value) : 1;
        }

        // ------------------------------------------------------------ 切片 URL

        /// <summary>
        /// 切片地址。{base}/{face}/{level}/{行}/{level}_{face}_{行}_{列}.jpg
        /// 补零规则两种都试过才知道哪种能用，所以这里把 bool pad 交给调用方。
        /// </summary>
        public static string TileUrl(YunScene s, string face, int row, int col, bool pad)
        {
            if (s == null) return null;
            string lv = "l" + s.Level;
            if (pad)
                return string.Format("{0}/{1}/{2}/{3:00}/{4}_{1}_{3:00}_{5:00}.jpg", s.Base, face, lv, row, lv, col);
            return string.Format("{0}/{1}/{2}/{3}/{4}_{1}_{3}_{5}.jpg", s.Base, face, lv, row, lv, col);
        }

        /// <summary>整面图（mobile_%s.jpg）的地址，作为抓不到切片时的退路。</summary>
        public static string MobileUrl(YunScene s, string face)
        {
            if (s == null || string.IsNullOrEmpty(s.MobileBase)) return null;
            return s.MobileBase.Replace("%s", face);
        }

        /// <summary>是不是一张真 JPEG。CDN 对不存在的 key 会回 200 + XML 错误体。</summary>
        public static bool IsJpeg(byte[] b)
        {
            return b != null && b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8 && b[b.Length - 2] == 0xFF && b[b.Length - 1] == 0xD9;
        }

        // ------------------------------------------------------------ 导入

        /// <summary>
        /// 抓一个场景，转换完存到头显本地。
        ///
        /// 全过程分四段，每段之间 yield 一次，主线程不会被卡死：
        ///   探网格（2~4 次请求）→ 下切片（n²×6 张）→ 拼面 + 转等距柱状（GPU）→ 存盘
        /// </summary>
        ///
        /// host 是用来启动并发下载协程的（静态类自己不能 StartCoroutine）。
        public static IEnumerator Import(YunScene s, MonoBehaviour host, Action<string> status,
                                          Action<float> progress, Action<string> ok, Action<string> fail)
        {
            if (s == null || string.IsNullOrEmpty(s.Base))
            {
                fail("场景信息不全");
                yield break;
            }

            // ---- 1. 探网格与补零规则
            if (status != null) status("探测切片网格…");
            if (progress != null) progress(0.01f);

            bool pad = false;
            int grid = 0;
            int faceSize = 0;

            for (int p = 0; p < 2 && grid == 0; p++)
            {
                bool usePad = (p == 1);
                int n = Mathf.CeilToInt(s.FaceSize / (float)Tile);
                if (n < 1) n = 1;
                if (n > 16) n = 16;

                for (int tryN = n; tryN >= 1; tryN--)
                {
                    byte[] probe = null;
                    yield return Http.GetBytes(TileUrl(s, "f", 1, tryN, usePad),
                        delegate (byte[] b) { probe = b; },
                        delegate (string e) { probe = null; });

                    if (IsJpeg(probe))
                    {
                        // 末列切片的宽度 = 末列剩下的那一段，拼上就是真实面宽
                        int w = LastTileWidth(probe);
                        int probed = (tryN - 1) * Tile + w;

                        // 面宽优先用 XML 里写的 tiledimagewidth（那是 krpano 自己的权威值），
                        // 但前提是网格装得下它；装不下才用探测值。
                        // 反过来不行：探测值在「末列是满 512」的网格上会算成 n*512，
                        // 比真实面宽大一圈，内容就会被缩得不对。
                        int face = (s.FaceSize > 0 && s.FaceSize <= tryN * Tile) ? s.FaceSize : probed;
                        if (face <= 0) face = probed;

                        // 顺带确认第一行第一列也是 JPEG（补零规则对整行一致）
                        byte[] probe2 = null;
                        yield return Http.GetBytes(TileUrl(s, "f", 1, 1, usePad),
                            delegate (byte[] b) { probe2 = b; },
                            delegate (string e) { probe2 = null; });
                        if (!IsJpeg(probe2)) continue;

                        pad = usePad;
                        grid = tryN;
                        faceSize = face;
                        break;
                    }
                }
            }

            if (grid == 0)
            {
                // 切片抓不到：退到整面图（mobile_%s.jpg），画质低一档但流程能走通
                if (status != null) status("没有切片层级，改用整面图…");
                yield return ImportMobileFaces(s, status, progress, ok, fail);
                yield break;
            }

            // 面宽决定输出分辨率：等距柱状宽度 = 面宽 × 4。
            // 面宽 4352（实测很多作品都有）→ 17408 → 收到 16384，就是 16K。
            int faceTex = Mathf.Min(faceSize, MaxFaceTex);
            int outW = Mathf.Min(faceTex * 4, MaxOutWidth);
            outW = Mathf.Min(outW, Mathf.Max(2048, SystemInfo.maxTextureSize));
            outW -= outW % 2;
            int outH = outW / 2;

            if (status != null) status(string.Format("下载切片 {0}×{0}×6…", grid));
            if (progress != null) progress(0.03f);

            // ---- 2. 下切片
            var faces = new Texture2D[6];
            int total = grid * grid * 6;
            int got = 0, missing = 0;

            for (int fi = 0; fi < 6; fi++)
            {
                string face = Faces[fi];
                int bufW = faceTex;
                var buf = new Color32[bufW * bufW];
                float scale = (float)faceTex / faceSize;

                // 逐行取，行内再分批并发。
                //
                // 一行有 grid 列（7×7 的网格就是 7 列），一批只发 Concurrency 个 ——
                // 【这里必须把整行都取完】之前写成「每行只取从 v 开始的 3 个」，
                // 结果 49 片的网格只下了 18 片，拼接出来的面会缺一大块而看不出错。
                for (int v = 1; v <= grid; v++)
                {
                    for (int c0 = 1; c0 <= grid; c0 += Concurrency)
                    {
                        int n = Mathf.Min(Concurrency, grid - c0 + 1);
                        var state = new int[n];
                        var data = new byte[n][];
                        var errs = new string[n];

                        for (int k = 0; k < n; k++)
                        {
                            int kk = k;
                            int col = c0 + kk;
                            string url = TileUrl(s, face, v, col, pad);
                            state[kk] = 0;
                            host.StartCoroutine(Http.GetBytes(url,
                                delegate (byte[] b) { data[kk] = b; state[kk] = 1; },
                                delegate (string e) { errs[kk] = e; state[kk] = 2; }));
                        }

                        while (true)
                        {
                            bool all = true;
                            for (int k = 0; k < n; k++) if (state[k] == 0) all = false;
                            if (all) break;
                            yield return null;
                        }

                        for (int k = 0; k < n; k++)
                        {
                            int col = c0 + k;   // 这一批的第 k 列
                            if (state[k] != 1 || !IsJpeg(data[k]))
                            {
                                missing++;
                                if (!string.IsNullOrEmpty(errs[k]))
                                    Debug.LogWarning("[Pano] 切片缺失 " + face + " " + v + "/" + col + " · " + errs[k]);
                                continue;
                            }

                            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                            tex.LoadImage(data[k], false);
                            int tw = tex.width, th = tex.height;
                            Color32[] px = tex.GetPixels32();
                            UnityEngine.Object.Destroy(tex);

                            // 贴到目标位置：第 (v,col) 块的左上角
                            int dx = (col - 1) * Tile;
                            int dy = (v - 1) * Tile;
                            Paste(buf, bufW, px, tw, th, dx, dy, scale, faceSize);
                            got++;
                        }

                        if (progress != null)
                            progress(0.03f + 0.62f * (got + missing) / Mathf.Max(total, 1));
                    }
                }

                faces[fi] = MakeFaceTexture(buf, bufW);
                if (faces[fi] == null)
                {
                    for (int q = 0; q < 6; q++) if (faces[q] != null) UnityEngine.Object.Destroy(faces[q]);
                    fail("面图拼装失败（" + face + "）");
                    yield break;
                }
            }

            if (missing > 0)
                Debug.LogWarning("[Pano] 720yun 切片缺 " + missing + "/" + total + " 张");

            // 缺得多就别硬拼了：拼出来的面会是一块块黑洞，比报错更难查。
            if (total > 0 && missing > total / 8)
            {
                for (int q = 0; q < 6; q++) if (faces[q] != null) UnityEngine.Object.Destroy(faces[q]);
                fail("切片缺失过多（" + missing + "/" + total + "），换一个链接试试");
                yield break;
            }

            // ---- 3. 转等距柱状
            if (status != null) status("转换等距柱状…");
            if (progress != null) progress(0.68f);
            yield return null;

            // 转换。16K 的峰值内存很吃紧（输出贴图 402 MB + 六面 402 MB + RT 134 MB），
            // 失败就自动降一档重试 —— 总比整个进程被 Android 杀掉强。
            Texture2D eq = null;
            int tryW = outW;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (tryW < 2048) break;
                int bandRows = CubeToEquirect.BandRowsFor(tryW, tryW / 2);
                eq = CubeToEquirect.Convert(faces, tryW, tryW / 2, bandRows);
                if (eq != null) { outW = tryW; outH = tryW / 2; break; }
                Debug.LogWarning("[Pano] " + tryW + " 宽的转换失败，降一档再试");
                tryW /= 2;
            }

            for (int q = 0; q < 6; q++) if (faces[q] != null) UnityEngine.Object.Destroy(faces[q]);
            faces = null;

            if (eq == null)
            {
                fail("等距柱状转换失败");
                yield break;
            }

            // ---- 4. 存盘
            if (status != null) status("写入头显…");
            if (progress != null) progress(0.82f);
            yield return null;

            string slug = MakeSlug(s);
            string tag = (outW / 1024) + "K";

            byte[] jpg = null;
            try { jpg = eq.EncodeToJPG(86); }
            catch (Exception e) { Debug.LogWarning("[Pano] JPEG 编码失败：" + e.Message); }
            if (jpg == null || jpg.Length == 0)
            {
                UnityEngine.Object.Destroy(eq);
                fail("JPEG 编码失败");
                yield break;
            }

            string dir = LocalStore.Root();
            if (string.IsNullOrEmpty(dir))
            {
                UnityEngine.Object.Destroy(eq);
                fail("本地目录不可用");
                yield break;
            }

            string fileName = slug + "_" + tag + ".jpg";
            try
            {
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, fileName), jpg);
            }
            catch (Exception e)
            {
                UnityEngine.Object.Destroy(eq);
                fail("写入失败：" + e.Message);
                yield break;
            }

            // 缩略图：从等距柱状图直接缩
            if (progress != null) progress(0.9f);
            yield return null;

            string thumbName = slug + "_1k.jpg";
            byte[] thumb = MakeThumb(eq, 384, 192);
            if (thumb != null)
            {
                try { System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, thumbName), thumb); }
                catch (Exception) { }
            }

            UnityEngine.Object.Destroy(eq);

            // ---- 5. 登记进本地清单
            var tier = new PanoTier
            {
                tag = tag,
                w = outW,
                h = outH,
                file = fileName,
                bytes = jpg.Length,
            };

            var scene = new PanoScene
            {
                slug = slug,
                title = string.IsNullOrEmpty(s.Title) ? slug : s.Title,
                note = s.Group,
                group = s.Group,
                thumb = thumb != null ? thumbName : null,
                tiers = new[] { tier },
            };

            if (!LocalStore.Upsert(scene))
            {
                fail("本地清单写入失败");
                yield break;
            }

            if (progress != null) progress(1f);
            ok(slug);
        }

        /// <summary>
        /// 退路：没有切片层级时，用 720yun 自带的单层六面图（mobile_%s.jpg）。
        /// 画质低一档（面宽通常 1536 → 6K），但流程完全一致。
        /// </summary>
        static IEnumerator ImportMobileFaces(YunScene s, Action<string> status, Action<float> progress,
                                              Action<string> ok, Action<string> fail)
        {
            var faces = new Texture2D[6];
            for (int fi = 0; fi < 6; fi++)
            {
                byte[] data = null;
                yield return Http.GetBytes(MobileUrl(s, Faces[fi]),
                    delegate (byte[] b) { data = b; },
                    delegate (string e) { data = null; });
                if (!IsJpeg(data))
                {
                    for (int q = 0; q < 6; q++) if (faces[q] != null) UnityEngine.Object.Destroy(faces[q]);
                    fail("整面图也取不到：" + Faces[fi]);
                    yield break;
                }

                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.LoadImage(data, false);
                int w = tex.width;
                var px = tex.GetPixels32();
                UnityEngine.Object.Destroy(tex);

                int side = Mathf.Min(w, MaxFaceTex);
                var buf = new Color32[side * side];
                ResampleInto(px, w, w, buf, side, side, w);
                faces[fi] = MakeFaceTexture(buf, side);
                if (progress != null) progress(0.03f + 0.65f * (fi + 1) / 6f);
            }

            int faceTex = faces[0].width;
            int outW = Mathf.Min(faceTex * 4, MaxOutWidth);
            outW = Mathf.Min(outW, Mathf.Max(2048, SystemInfo.maxTextureSize));
            outW -= outW % 2;

            if (status != null) status("转换等距柱状…");
            yield return null;

            Texture2D eq = null;
            int tryW = outW;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (tryW < 2048) break;
                int bandRows = CubeToEquirect.BandRowsFor(tryW, tryW / 2);
                eq = CubeToEquirect.Convert(faces, tryW, tryW / 2, bandRows);
                if (eq != null) { outW = tryW; break; }
                Debug.LogWarning("[Pano] " + tryW + " 宽的转换失败，降一档再试");
                tryW /= 2;
            }
            for (int q = 0; q < 6; q++) if (faces[q] != null) UnityEngine.Object.Destroy(faces[q]);
            if (eq == null) { fail("等距柱状转换失败"); yield break; }

            string slug = MakeSlug(s);
            string tag = (outW / 1024) + "K";
            byte[] jpg = null;
            try { jpg = eq.EncodeToJPG(86); } catch (Exception) { }
            if (jpg == null || jpg.Length == 0)
            {
                UnityEngine.Object.Destroy(eq);
                fail("JPEG 编码失败");
                yield break;
            }

            string dir = LocalStore.Root();
            if (string.IsNullOrEmpty(dir)) { UnityEngine.Object.Destroy(eq); fail("本地目录不可用"); yield break; }

            string fileName = slug + "_" + tag + ".jpg";
            try { System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, fileName), jpg); }
            catch (Exception e) { UnityEngine.Object.Destroy(eq); fail("写入失败：" + e.Message); yield break; }

            byte[] thumb = MakeThumb(eq, 384, 192);
            if (thumb != null)
                try { System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, slug + "_1k.jpg"), thumb); }
                catch (Exception) { }

            UnityEngine.Object.Destroy(eq);

            LocalStore.Upsert(new PanoScene
            {
                slug = slug,
                title = string.IsNullOrEmpty(s.Title) ? slug : s.Title,
                note = s.Group,
                group = s.Group,
                thumb = thumb != null ? slug + "_1k.jpg" : null,
                tiers = new[] { new PanoTier { tag = tag, w = outW, h = outW / 2, file = fileName, bytes = jpg.Length } },
            });

            if (progress != null) progress(1f);
            ok(slug);
        }

        // ------------------------------------------------------------ 像素处理

        /// <summary>切片末尾那一块的宽度（用来推真实面宽）。</summary>
        static int LastTileWidth(byte[] jpeg)
        {
            // 不去解 JPEG 头 —— 直接用解码后的宽度更准，代价是解一次码。
            // 这里只在探测阶段跑一次，可以接受。
            try
            {
                var t = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                t.LoadImage(jpeg, false);
                int w = t.width;
                UnityEngine.Object.Destroy(t);
                return w;
            }
            catch (Exception) { return Tile; }
        }

        /// <summary>
        /// 把一块切片贴进面图缓冲。
        ///
        /// 切片是 512×512（末行末列不满），面图最终要缩到 faceTex。
        /// 这里直接按比例写入目标位置，省掉一次整幅重采样。
        /// </summary>
        static void Paste(Color32[] buf, int bufW, Color32[] px, int tw, int th,
                          int dx, int dy, float scale, int faceSize)
        {
            int dstW = Mathf.Max(1, Mathf.RoundToInt(tw * scale));
            int dstH = Mathf.Max(1, Mathf.RoundToInt(th * scale));
            int ox = Mathf.RoundToInt(dx * scale);
            int oy = Mathf.RoundToInt(dy * scale);

            for (int y = 0; y < dstH; y++)
            {
                int dy2 = oy + y;
                if (dy2 < 0 || dy2 >= bufW) continue;
                int sy = Mathf.Min(th - 1, (int)((y + 0.5f) / scale));
                if (sy < 0) sy = 0;
                // 切片是 Unity 顺序（第 0 行是「下」），缓冲约定是「第 0 行是面的上沿」。
                // 所以：切片行要翻一次（取 th-1-sy），缓冲行不再翻 —— 翻两次会上下颠倒。
                int srcRow = th - 1 - sy;
                int dstRow = dy2;

                for (int x = 0; x < dstW; x++)
                {
                    int dx2 = ox + x;
                    if (dx2 < 0 || dx2 >= bufW) continue;
                    int sx = Mathf.Min(tw - 1, (int)((x + 0.5f) / scale));
                    if (sx < 0) sx = 0;
                    buf[dstRow * bufW + dx2] = px[srcRow * tw + sx];
                }
            }
        }

        /// <summary>缓冲 → 贴图。缓冲第 0 行是「上」，贴图第 0 行是「下」，这里翻转。</summary>
        static Texture2D MakeFaceTexture(Color32[] buf, int size)
        {
            try
            {
                var flipped = new Color32[size * size];
                for (int y = 0; y < size; y++)
                    Array.Copy(buf, (size - 1 - y) * size, flipped, y * size, size);

                var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
                tex.SetPixels32(flipped);
                // makeNoLongerReadable=true：CPU 副本立刻丢掉。
                // 六张面各 16.8 MB，留着就是 100 MB 白占内存，而这张图只是拿来当
                // 转换的输入，转完就扔。
                tex.Apply(false, true);
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                return tex;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Pano] 面图贴图失败：" + e.Message);
                return null;
            }
        }

        /// <summary>整幅重采样（双线性）。src 是「上为第 0 行」的缓冲。</summary>
        static void ResampleInto(Color32[] src, int srcW, int srcH, Color32[] dst, int dstW, int dstH, int crop)
        {
            float kx = (float)crop / dstW;
            float ky = (float)crop / dstH;

            for (int y = 0; y < dstH; y++)
            {
                float fy = (y + 0.5f) * ky - 0.5f;
                int y0 = Mathf.Clamp(Mathf.FloorToInt(fy), 0, crop - 1);
                int y1 = Mathf.Min(y0 + 1, crop - 1);
                float wy = fy - y0;

                int s0 = srcH - 1 - y0;   // 翻转
                int s1 = srcH - 1 - y1;

                for (int x = 0; x < dstW; x++)
                {
                    float fx = (x + 0.5f) * kx - 0.5f;
                    int x0 = Mathf.Clamp(Mathf.FloorToInt(fx), 0, crop - 1);
                    int x1 = Mathf.Min(x0 + 1, crop - 1);
                    float wx = fx - x0;

                    Color32 a = src[s0 * srcW + x0];
                    Color32 b = src[s0 * srcW + x1];
                    Color32 c = src[s1 * srcW + x0];
                    Color32 d = src[s1 * srcW + x1];

                    dst[y * dstW + x] = new Color32(
                        (byte)(a.r + (b.r - a.r) * wx + (c.r - a.r) * wy + (a.r - b.r - c.r + d.r) * wx * wy),
                        (byte)(a.g + (b.g - a.g) * wx + (c.g - a.g) * wy + (a.g - b.g - c.g + d.g) * wx * wy),
                        (byte)(a.b + (b.b - a.b) * wx + (c.b - a.b) * wy + (a.b - b.b - c.b + d.b) * wx * wy),
                        255);
                }
            }
        }

        /// <summary>从等距柱状图缩一张缩略图。</summary>
        static byte[] MakeThumb(Texture2D src, int w, int h)
        {
            try
            {
                var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32);
                rt.Create();
                Graphics.Blit(src, rt);
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                var small = new Texture2D(w, h, TextureFormat.RGB24, false);
                small.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                small.Apply(false, false);
                RenderTexture.active = prev;
                rt.Release();
                UnityEngine.Object.Destroy(rt);
                byte[] jpg = small.EncodeToJPG(80);
                UnityEngine.Object.Destroy(small);
                return jpg;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Pano] 缩略图生成失败：" + e.Message);
                return null;
            }
        }

        /// <summary>用标题和层级生成一个稳定的 slug。</summary>
        static string MakeSlug(YunScene s)
        {
            string raw = (s.Group ?? "") + "_" + (s.Title ?? "") + "_" + s.Level + "_" + s.FaceSize;
            var sb = new System.Text.StringBuilder("yun");
            foreach (char c in raw)
            {
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
            }
            // 批量导入时的去重后缀：单场景导入不受影响，slug 和以前一样。
            if (!string.IsNullOrEmpty(s.Suffix)) sb.Append(s.Suffix.ToLowerInvariant());
            string slug = sb.ToString();
            if (slug.Length > 60) slug = slug.Substring(0, 60);
            return slug;
        }
    }
}
