using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Pano
{
    /// <summary>
    /// 头显本地的全景库。
    ///
    /// 【为什么全景图要搬到头显上】
    /// 以前是「Mac 上放图，App 通过 HTTP 去取」：电脑关机、换网络、Wi-Fi 断了，
    /// 头显里就什么都看不了。全景这种几十上百 MB 的东西，本来就该跟着显示设备走 ——
    /// 头显插上自己的 Wi-Fi 就能用，不依赖任何一台电脑。
    ///
    /// 目录：/storage/emulated/0/Android/data/com.wangguan.pano/files/pano/
    ///   manifest.json      清单（和服务器上那份同结构）
    ///   &lt;slug&gt;_8k.jpg   等距柱状全景
    ///   &lt;slug&gt;_1k.jpg   缩略图
    ///
    /// 清单里存的是**文件名**，拼 URL 时前缀用 file://  + 绝对路径，
    /// 于是 PanoModel.Build 一个字都不用改 —— 本地图和服务器图走同一条加载链路。
    /// </summary>
    public static class LocalStore
    {
        public const string ManifestName = "manifest.json";
        const string SubDir = "pano";

        /// <summary>全景库根目录。拿不到就返回 null。</summary>
        public static string Root()
        {
            try
            {
                string shared = DevicePaths.SharedFilesDir();
                if (string.IsNullOrEmpty(shared)) return null;
                string dir = Path.Combine(shared, SubDir);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
            catch (Exception e)
            {
                Debug.Log("[Pano] 本地全景目录不可用：" + e.Message);
                return null;
            }
        }

        /// <summary>给清单用的 base。形如 file:///storage/.../files/pano/</summary>
        public static string BaseUrl()
        {
            string dir = Root();
            if (string.IsNullOrEmpty(dir)) return null;
            return "file://" + dir.Replace("\\", "/") + "/";
        }

        public static string ManifestPath()
        {
            string dir = Root();
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, ManifestName);
        }

        /// <summary>某个文件的绝对路径。</summary>
        public static string FilePath(string fileName)
        {
            string dir = Root();
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName)) return null;
            return Path.Combine(dir, fileName);
        }

        /// <summary>读本地清单。没有文件、或者文件坏了，都当成「空的」而不是报错。</summary>
        public static PanoManifest LoadManifest()
        {
            try
            {
                string p = ManifestPath();
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) return null;
                string json = File.ReadAllText(p);
                if (string.IsNullOrEmpty(json)) return null;
                var m = JsonUtility.FromJson<PanoManifest>(json);
                if (m == null || m.scenes == null || m.scenes.Length == 0) return null;
                return m;
            }
            catch (Exception e)
            {
                Debug.Log("[Pano] 本地清单读取失败：" + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 写清单。先写临时文件再改名 —— 头显上随手就断电/切后台，
        /// 写到一半的 manifest.json 会让整个库读不出来。
        /// </summary>
        public static bool SaveManifest(PanoManifest m)
        {
            try
            {
                string p = ManifestPath();
                if (string.IsNullOrEmpty(p)) return false;
                string tmp = p + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(m, true));
                if (File.Exists(p)) File.Delete(p);
                File.Move(tmp, p);
                return true;
            }
            catch (Exception e)
            {
                Debug.Log("[Pano] 本地清单写入失败：" + e.Message);
                return false;
            }
        }

        /// <summary>把一条场景并进清单（同 slug 就**原地**覆盖，绝不挪动位置）。</summary>
        public static bool Upsert(PanoScene scene)
        {
            if (scene == null || string.IsNullOrEmpty(scene.slug)) return false;

            var m = LoadManifest();
            var list = new List<PanoScene>();
            if (m != null && m.scenes != null) list.AddRange(m.scenes);

            // 【原地覆盖，不能先删后加】
            //
            // 原来是 list.RemoveAt(i) 再 list.Add(scene) —— 每下载一张，
            // 这条就从清单中间被搬到末尾。后果有两层：
            //   · 服务器连不上时画布直接用本地清单的顺序，于是一下载顺序就乱；
            //   · 就算服务器在线，清单里的顺序每次下载都在变，白白制造噪音。
            // 用户的原话是「下载后不要更改它们在画布上的顺序和位置」。
            // 同 slug 原位替换，新 slug 才追加到末尾。
            int hit = -1;
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null && list[i].slug == scene.slug) { hit = i; break; }

            if (hit >= 0) list[hit] = scene;
            else list.Add(scene);

            // 【_pack 必须带过去】它是「内置资源已经释放过」的凭据。
            // 原来这里 new 了一个只填 scenes 的清单，_pack 归零，
            // 于是每次下载完一张图、下次启动都会认为「从没释放过内置包」，
            // 把内置那批图重新灌一遍 —— 用户看到的是一次莫名的长时间启动。
            return SaveManifest(new PanoManifest
            {
                scenes = list.ToArray(),
                _pack = m != null ? m._pack : 0,
            });
        }

        /// <summary>
        /// 删掉一条场景（连同它的图文件）。返回是否真的删到了东西。
        ///
        /// 【为什么要检查文件而不是只查清单】用户可能在文件管理器里已经删过图，
        /// 此时清单里有、文件没了。只改清单也算「删干净了」，所以这里对
        /// 「清单有但文件没了」也返回 true —— 否则画布上那个删除按钮
        /// 会一直报「本地没有这一份」。
        /// </summary>
        public static bool Remove(string slug)
        {
            var m = LoadManifest();
            if (m == null || m.scenes == null) return false;

            var list = new List<PanoScene>();
            bool hit = false;
            for (int i = 0; i < m.scenes.Length; i++)
            {
                var s = m.scenes[i];
                if (s != null && s.slug == slug) { hit = true; DeleteFiles(s); continue; }
                list.Add(s);
            }
            if (!hit) return false;
            SaveManifest(new PanoManifest
            {
                scenes = list.ToArray(),
                _pack = m._pack,       // 同上：不能丢，否则内置包会被重灌
            });
            return true;
        }

        /// <summary>
        /// 清空整个本地库：删光图片文件 + 把清单重置成「空库但已是最新资源包」。
        /// 返回清掉了多少条场景。
        ///
        /// 【为什么不能直接删清单】
        /// 启动时 EnsureBundledPano 的判据是「清单里的 _pack 是否 >= 内置的 pack」。
        /// 清单不存在就等于 _pack=0 → 会把内置那几十张图**重新释放一遍**，
        /// 用户好不容易清干净，重启之后全回来了 —— 清除功能等于白做。
        ///
        /// 所以这里保留清单文件，只是写成一个空的 scenes 数组，并把 _pack 填成
        /// 调用方传进来的内置包号。这样：
        ///   · 本地确实空了（scenes 为空 → Count()=0，BuildItems() 为空）
        ///   · 内置资源不会自动回灌（_pack 已到位）
        /// 用户想重新要回内置图，走「全部下载到头显」或再装一次包。
        ///
        /// 【为什么不删目录】目录可能被其它模块（诊断文件）共用，删目录有风险。
        /// 只删 pano 子目录里的文件，范围可控。
        /// </summary>
        /// <param name="keepPack">内置资源包号。调用方从内置清单读到，防止清空后被自动回灌。</param>
        public static int ClearAll(int keepPack = 0)
        {
            int n = Count();

            try
            {
                string dir = Root();
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    // 只删这个库目录下的文件，不递归删子目录 —— 本来就不会建子目录。
                    var files = Directory.GetFiles(dir);
                    for (int i = 0; i < files.Length; i++)
                    {
                        try { File.Delete(files[i]); }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.Log("[Pano] 清空本地库失败：" + e.Message);
            }

            // 写回一个空库清单，带上包号。失败也不算致命 —— 最多是内置图下次被释放回来。
            try
            {
                SaveManifest(new PanoManifest { scenes = new PanoScene[0], _pack = keepPack });
            }
            catch (Exception) { }

            return n;
        }

        static void DeleteFiles(PanoScene s)
        {
            try
            {
                if (!string.IsNullOrEmpty(s.thumb)) TryDelete(s.thumb);
                if (s.tiers != null)
                    for (int i = 0; i < s.tiers.Length; i++)
                        if (s.tiers[i] != null && !string.IsNullOrEmpty(s.tiers[i].file)) TryDelete(s.tiers[i].file);
            }
            catch (Exception) { }
        }

        static void TryDelete(string fileName)
        {
            try
            {
                string p = FilePath(fileName);
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) File.Delete(p);
            }
            catch (Exception) { }
        }

        /// <summary>本地库里有几张（只数清单条目，**不保证文件在**）。</summary>
        public static int Count()
        {
            var m = LoadManifest();
            return m == null || m.scenes == null ? 0 : m.scenes.Length;
        }

        /// <summary>
        /// 本地库里**真正能播**的有几张 —— 清单有且文件在。
        ///
        /// 【为什么不直接用 Count()】
        /// v1.60 把内置大图移出了 APK，但 APK 里的 manifest.json 还带着
        /// 全部 84 条 tiers。于是 Count() 会一直报 84，而实际文件是 0 张。
        /// 状态行上写「本地84」会让排查彻底走偏 —— 我第一眼就被它骗了，
        /// 以为内置资源已经释放好了。
        /// 这个方法逐个 stat，84 次系统调用在一次状态刷新里完全可以接受
        /// （状态行本来就是 3.5 秒才刷一次）。
        /// </summary>
        public static int PlayableCount()
        {
            var m = LoadManifest();
            if (m == null || m.scenes == null) return 0;
            int n = 0;
            for (int i = 0; i < m.scenes.Length; i++)
                if (SceneFilesExist(m.scenes[i])) n++;
            return n;
        }

        /// <summary>某个文件是否真的在本地库里（只 stat 一次）。</summary>
        public static bool HasFile(string fileName)
        {
            try
            {
                string p = FilePath(fileName);
                return !string.IsNullOrEmpty(p) && File.Exists(p) && new FileInfo(p).Length > 0;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// 把本地清单变成可播放列表。
        ///
        /// 【v1.60 起必须过滤掉「清单有、文件没了」的条目】
        ///
        /// 内置大图已经移出 APK，但 APK 里那份 manifest.json 还在（它是画布的数据源），
        /// 里面 84 条 tiers 全都指向本地不存在的大图文件。
        /// 如果照旧把这些条目原样返回：
        ///   · 画布上 84 张卡**全部亮「本地」徽标**（判据是 URL 不是 http），
        ///     而实际一张都打不开 —— 这是最坏的一种谎言；
        ///   · 合并时它们还会被当成能播的本地条目优先用掉（旧 AppendMerged 的规则）。
        ///     现在的 MergeItems 用 LocalReady() 当门槛，这类幽灵条目会被直接跳过，
        ///     但这里仍然过滤掉，避免列表里出现「指向不存在文件」的 item。
        /// 所以这里直接按「文件真的在」过滤，留下的才是真能播的本地条目。
        ///
        /// 过滤后为空是正常状态：远程清单会补齐整个列表，
        /// 而每一条都处于「本地没有、知道去哪拿」的状态，正好是 OpenFlow 的输入。
        /// </summary>
        public static List<PanoItem> BuildItems()
        {
            var list = new List<PanoItem>();
            var m = LoadManifest();
            string baseUrl = BaseUrl();
            if (m == null || string.IsNullOrEmpty(baseUrl)) return list;

            var alive = new List<PanoScene>();
            if (m.scenes != null)
            {
                for (int i = 0; i < m.scenes.Length; i++)
                {
                    var s = m.scenes[i];
                    if (s == null) continue;
                    if (SceneFilesExist(s)) alive.Add(s);
                }
            }
            if (alive.Count == 0) return list;

            list.AddRange(PanoModel.Build(new PanoManifest { scenes = alive.ToArray(), _pack = m._pack }, baseUrl));
            return list;
        }

        /// <summary>
        /// 本地这一条已经有到多宽。没有就是 0。
        ///
        /// 「下载到头显」靠它判断要不要重下：本地只存过 4K、而清单里已有 10K 时，
        /// 原来看到 Has() 为 true 就直接跳过，于是本地永远是 4K。
        /// </summary>
        public static int LocalMaxWidth(string slug)
        {
            if (string.IsNullOrEmpty(slug)) return 0;
            var m = LoadManifest();
            if (m == null || m.scenes == null) return 0;

            for (int i = 0; i < m.scenes.Length; i++)
            {
                var s = m.scenes[i];
                if (s == null || s.slug != slug) continue;

                // 【必须验文件，v1.61 修的致命 bug】
                //
                // 这条判断原来只读清单里的 w，不问文件在不在。v1.60 把 84 张
                // 全景大图移出了 APK，但 APK 里那份 manifest.json 还留着 ——
                // 它被释放到本地库之后，84 条全都写着 w=16384，而对应的大图
                // 一张都不存在。于是：
                //   · SyncAllFlow 对每一张都算 have=16384 >= want=16384 → 全部跳过；
                //   · DownloadToHeadset 直接 toast「已经是最高档」然后 return。
                // 用户看到的现象就是「一键下载按了没反应」。
                //
                // 点开单张图之所以还能下载，是因为 OpenFlow 走的是另一条
                // 不比较档位的路径 —— 所以这个 bug 只砸在批量下载上，
                // 查日志时特别容易看歪。文件不在就等于没存过，返回 0。
                if (!SceneFilesExist(s)) return 0;

                int w = 0;
                if (s.tiers != null)
                    for (int t = 0; t < s.tiers.Length; t++)
                        if (s.tiers[t] != null && s.tiers[t].w > w) w = s.tiers[t].w;
                return w;
            }
            return 0;
        }

        /// <summary>
        /// 某个 slug 是否已经在本地库里、**且文件真的还在**。
        /// 用于「这张图要不要再下载一遍」的判断 —— 已经存过的直接播本地的。
        ///
        /// 【必须验文件，不能只查清单】
        /// 用户可以用文件管理器直接删掉 pano 目录里的图，清单不会跟着变。
        /// 只查清单就会认为「本地有」→ 播放 file:// 失败 → 黑屏。
        /// 这个检查只 stat 一次，代价可以忽略。
        /// </summary>
        public static bool Has(string slug)
        {
            if (string.IsNullOrEmpty(slug)) return false;
            var m = LoadManifest();
            if (m == null || m.scenes == null) return false;
            for (int i = 0; i < m.scenes.Length; i++)
            {
                var s = m.scenes[i];
                if (s == null || s.slug != slug) continue;
                return SceneFilesExist(s);
            }
            return false;
        }

        /// <summary>这条场景的图文件是否都还在（缩略图不算，缺封面不影响播放）。</summary>
        static bool SceneFilesExist(PanoScene s)
        {
            if (s == null || s.tiers == null) return false;
            bool any = false;
            for (int i = 0; i < s.tiers.Length; i++)
            {
                var t = s.tiers[i];
                if (t == null || string.IsNullOrEmpty(t.file)) continue;
                try
                {
                    string p = FilePath(t.file);
                    if (string.IsNullOrEmpty(p) || !File.Exists(p)) return false;
                    any = true;
                }
                catch (Exception) { return false; }
            }
            return any;
        }

        /// <summary>
        /// 把服务器上的一条场景搬进本地库。
        ///
        /// 【为什么要这一步】需求是「全景图存在头显里，不依赖电脑」。
        /// 只靠 720yun 导入的话，电脑上原来那批图永远搬不过来 ——
        /// 所以这里给服务器图也开一条同样的路：下载 → 存本地 → 登记清单。
        ///
        /// 下载的是**当前正在用的那一档**（调用方决定），不是全部档位：
        /// 8K 一张 128 MB，全下的话几十张就是几个 GB，头显的存储和下载时间都吃不消。
        /// 存哪一档，之后就播哪一档 —— 清单里 tiers 只会有这一项。
        /// </summary>
        /// <param name="item">服务器上的条目</param>
        /// <param name="tierIdx">要下载的档位下标</param>
        /// <param name="savedName">存下来的全景文件名</param>
        /// <param name="savedThumbName">存下来的缩略图文件名（可空）</param>
        public static bool StoreServerItem(PanoItem item, int tierIdx,
                                           string savedName, string savedThumbName)
        {
            if (item == null || tierIdx < 0 || tierIdx >= item.TierCount) return false;
            if (string.IsNullOrEmpty(savedName)) return false;

            var tier = new PanoTier
            {
                tag = item.TierTag != null ? item.TierTag[tierIdx] : "IMG",
                w = item.TierW[tierIdx],
                h = item.TierH[tierIdx],
                file = savedName,
                bytes = item.TierBytes != null ? item.TierBytes[tierIdx] : 0,
            };

            var scene = new PanoScene
            {
                slug = item.Slug,
                title = item.Title,
                group = item.Group,
                thumb = savedThumbName,
                tiers = new[] { tier },
            };

            return Upsert(scene);
        }

        /// <summary>把一段字节写进本地库目录，返回文件名（空表示失败）。</summary>
        public static string WriteFile(string fileName, byte[] bytes)
        {
            try
            {
                string dir = Root();
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName) || bytes == null) return null;
                string p = Path.Combine(dir, fileName);
                // 先写临时文件再改名：断电时不会留下半个文件被当成完整的图。
                string tmp = p + ".part";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(p)) File.Delete(p);
                File.Move(tmp, p);
                return fileName;
            }
            catch (Exception e)
            {
                Debug.Log("[Pano] 本地写入失败：" + e.Message);
                return null;
            }
        }
    }
}
