using System;
using System.Collections.Generic;

namespace Pano
{
    /// <summary>
    /// 服务器上 manifest.json 的镜像结构。字段名必须和 JSON 完全一致 ——
    /// Unity 的 JsonUtility 按名字反序列化，大小写敏感，多一个字段不会报错（忽略），
    /// 少一个字段就是默认值，所以这里宁可全写出来。
    /// </summary>
    [Serializable]
    public class PanoTier
    {
        public string tag;      // "8K" / "4K" / "1K"
        public int w;
        public int h;
        public string file;     // bund_8k.jpg
        public long bytes;
    }

    [Serializable]
    public class PanoScene
    {
        public string slug;
        public string title;
        public string note;
        public string group;
        public string thumb;
        public PanoTier[] tiers;
    }

    [Serializable]
    public class PanoManifest
    {
        public PanoScene[] scenes;

        /// <summary>
        /// 内置资源集版本号。APK 里那份带这个字段；用户本地下载出来的旧清单没有（= 0）。
        /// 启动时比较：本地 &lt; 内置 就把内置资源释放到可写目录。
        /// 以后换资源包只要把它 +1，就会自动重新释放（已存在的文件会跳过）。
        /// </summary>
        public int _pack;
    }

    /// <summary>
    /// 一个「可播放的场景」：把 manifest 里的一条摊平成播放器真正要的东西，
    /// 档位选择、URL 拼接、标题兜底都在这里一次算完，运行时不再碰原始 JSON。
    /// </summary>
    public class PanoItem
    {
        public string Slug;
        public string Title;      // 已去空、已截断
        public string Group;
        public string ThumbUrl;
        public string[] TierTag;  // 从高到低
        public string[] TierUrl;
        public int[] TierW;
        public int[] TierH;
        public long[] TierBytes;

        public int TierCount { get { return TierUrl == null ? 0 : TierUrl.Length; } }

        /// <summary>
        /// 本地这一条能不能直接播放。判据是「URL 指向本地文件，且文件真的还在」。
        ///
        /// 「清单里有这条」不等于「文件还在」：用户可能在文件管理器里删了图，
        /// 或者上次写入只落了清单没落图。播放前必须确认文件存在，
        /// 否则就是打开黑屏 —— 那时再回退到远程下载已经太晚。
        ///
        /// 来源不看额外字段，直接看 URL 是不是 file:// —— 这个约定在
        /// PanoApp.IsRemote 里已经用了很久，两处保持一致才不会互相打脸。
        /// </summary>
        public bool LocalReady()
        {
            if (TierCount == 0) return false;
            string url = TierUrl[0];
            if (!Http.IsLocal(url)) return false;
            try
            {
                string p = Http.ToPath(url);
                return !string.IsNullOrEmpty(p) && System.IO.File.Exists(p);
            }
            catch (Exception) { return false; }
        }

        /// <summary>在「宽度不超过 maxWidth」的档位里挑最大的那个；全都超限就退到最小档。</summary>
        public int PickTier(int maxWidth)
        {
            return PickTier(maxWidth, 0);
        }

        /// <summary>
        /// 同时受宽度和显存预算约束：解码后是 RGBA32，一张 8K 就是 8192×4096×4 = 128 MB。
        /// G2 只有 4 GB 内存，还要放两张 2048² 的眼缓冲，8K 已经是上限。
        /// </summary>
        public int PickTier(int maxWidth, long maxBytes)
        {
            if (TierCount == 0) return -1;
            for (int i = 0; i < TierCount; i++)
            {
                if (TierW[i] > maxWidth) continue;
                if (maxBytes > 0 && (long)TierW[i] * TierH[i] * 4L > maxBytes) continue;
                return i;
            }
            return TierCount - 1;
        }
    }

    public static class PanoModel
    {
        /// <summary>
        /// 把 manifest 转成可播放列表。任何一条缺字段都不该让整个列表挂掉 ——
        /// 720yun 抓回来的数据里确实有 title 为空、tiers 只有一档的情况。
        /// </summary>
        public static List<PanoItem> Build(PanoManifest manifest, string baseUrl)
        {
            var list = new List<PanoItem>();
            if (manifest == null || manifest.scenes == null) return list;

            foreach (var s in manifest.scenes)
            {
                if (s == null || string.IsNullOrEmpty(s.slug) || s.tiers == null || s.tiers.Length == 0)
                    continue;

                // 档位从高到低排，PickTier 只做一次线性扫描
                var tiers = new List<PanoTier>(s.tiers);
                tiers.Sort(delegate (PanoTier a, PanoTier b) { return b.w.CompareTo(a.w); });

                var item = new PanoItem
                {
                    Slug = s.slug,
                    Title = string.IsNullOrEmpty(s.title) ? s.slug : Clean(s.title),
                    Group = s.group,
                    ThumbUrl = string.IsNullOrEmpty(s.thumb) ? null : baseUrl + s.thumb,
                    TierTag = new string[tiers.Count],
                    TierUrl = new string[tiers.Count],
                    TierW = new int[tiers.Count],
                    TierH = new int[tiers.Count],
                    TierBytes = new long[tiers.Count],
                };

                for (int i = 0; i < tiers.Count; i++)
                {
                    item.TierTag[i] = string.IsNullOrEmpty(tiers[i].tag) ? (tiers[i].w + "px") : tiers[i].tag;
                    item.TierUrl[i] = baseUrl + tiers[i].file;
                    item.TierW[i] = tiers[i].w;
                    item.TierH[i] = tiers[i].h;
                    item.TierBytes[i] = tiers[i].bytes;
                }

                list.Add(item);
            }

            return list;
        }

        /// <summary>去掉多余的空白与换行；服务器上有些标题带 "\n"（720yun 的场景名）。</summary>
        static string Clean(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            bool lastSpace = false;
            foreach (char c in s)
            {
                char x = (c == '\n' || c == '\r' || c == '\t') ? ' ' : c;
                if (x == ' ')
                {
                    if (lastSpace) continue;
                    lastSpace = true;
                }
                else lastSpace = false;
                sb.Append(x);
            }
            return sb.ToString().Trim();
        }

        public static string Mb(long bytes)
        {
            if (bytes <= 0) return "-";
            if (bytes >= 1048576L) return (bytes / 1048576f).ToString("0.0") + " MB";
            return (bytes / 1024f).ToString("0") + " KB";
        }
    }
}
