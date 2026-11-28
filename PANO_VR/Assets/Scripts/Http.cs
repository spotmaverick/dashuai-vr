using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;

namespace Pano
{
    /// <summary>
    /// 只做两件事：取一段文本（manifest.json）、取一张图（全景 / 缩略图）。
    ///
    /// 一体机上没有 logcat，所以每一处失败都必须带着「哪个 URL、什么错误」返回给上层，
    /// 上层把它画到屏幕上。不要在这里 Debug.LogError 就算完 —— 那个日志没人看得到。
    /// </summary>
    public static class Http
    {
        public const int TimeoutSeconds = 20;

        /// <summary>
        /// 「多少秒没有任何进展就判定卡死」。见 SendRaw 里的看门狗注释。
        ///
        /// 取 15 秒：G2 上单张最大 38 MB，实测正常 Wi-Fi 下 3~6 秒下完，
        /// 15 秒无任何进度增长必然是连接坏了，不是「网慢」。
        /// 比 TimeoutSeconds(20) 小，所以正常情况下看门狗先于 Unity 自己的超时动手，
        /// 报出来的原因也更准（带百分比，能区分「没开始」和「下到一半断」）。
        /// </summary>
        const float _StallSeconds = 15f;

        /// <summary>
        /// 是不是本地文件。
        ///
        /// 全景图搬到头显本地之后，URL 就是 file:///storage/... 这种。
        /// UnityWebRequest 其实也支持 file://，但它走的是一套完全不同的错误处理，
        /// 而且在 release 包里对外部存储的权限表现不稳 —— 直接用 File IO 更可控，
        /// 失败时还能给出「哪个文件不存在」这种能看懂的提示。
        /// </summary>
        public static bool IsLocal(string url)
        {
            return !string.IsNullOrEmpty(url) && url.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>file:// URL 转成本地路径。</summary>
        public static string ToPath(string url)
        {
            if (!IsLocal(url)) return null;
            string p = url.Substring("file://".Length);
            return System.Uri.UnescapeDataString(p);
        }

        /// <summary>
        /// 桌面版 Chrome 的 UA。用户点名要这个，就用它。
        ///
        /// 【实测确认过能直接换】把 UA 从移动端换成这个之后，720yun 的两个环节都还正常：
        ///   抓页面 https://www.720yun.com/t/740jOOsu5w4 → 200，7370 字节，
        ///     内嵌 krpano 的 tiledimagewidth 三层（1910 / 956 / 512）一个不少；
        ///     和移动 UA 的页面逐行 diff 只有广告数组的字段顺序不同，切片数据完全一致。
        ///   取切片 ssl-panoimg17.720static.com → 200，image/jpeg 13727 字节。
        ///
        /// 【但 Referer 不能少】CDN 对「没有 Referer」的请求直接回 567 + 一段 HTML 错误体，
        /// 哪怕 UA 是标准浏览器也一样。ApplyBrowserHeaders 里必须给 720static 补上 Referer，
        /// 否则切片会集体失败，而页面却能正常打开 —— 这种「一半好一半坏」最难查。
        ///
        /// 移动端 UA 留着当备胎：CDN 偶尔会针对某个 UA 收紧策略，换回去还能救。
        /// </summary>
        public const string UaDesktop =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        /// <summary>移动端 Chrome 的 UA，作为备胎。</summary>
        public const string UaMobile =
            "Mozilla/5.0 (Linux; Android 8.1.0) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/150.0.0.0 Mobile Safari/537.36";

        /// <summary>
        /// UA 备胎顺序：先桌面 Chrome 120（用户点名要的那个），再移动端 Chrome。
        ///
        /// 【为什么要留一条链，而不是写死一个】
        /// CDN 针对 UA 的策略会变。今天桌面 UA 通，明天它就可能收紧，
        /// 到时候表现是「页面能开、切片全挂」——因为页面和切片走的是两套规则。
        /// 备胎的成本只是失败时多发一次请求，成功路径零开销。
        /// </summary>
        static readonly string[] UaChain = { UaDesktop, UaMobile };

        /// <summary>
        /// 发一次请求，把原始字节拿回来。
        ///
        /// 不直接调 fail —— 因为上层还要决定「要不要换一个 UA 再试」。
        /// 失败时只把错误字符串交给 onError，由调用方决定重试还是放弃。
        /// </summary>
        static IEnumerator SendRaw(string url, string ua, Action<byte[]> onData, Action<string> onText,
                                    Action<float> progress, Action<string> onError)
        {
            using (var req = UnityWebRequest.Get(url))
            {
                req.timeout = TimeoutSeconds;
                req.downloadHandler = new DownloadHandlerBuffer();
                ApplyBrowserHeaders(req, url, ua);

                UnityWebRequestAsyncOperation op;
                try { op = req.SendWebRequest(); }
                catch (Exception e) { if (onError != null) onError("发送失败 · " + e.Message); yield break; }

                // 【自己的看门狗 —— 这是唯一可靠的做法】
                //
                // 真机上抓到过「下载卡死在 92% 再也不动」：画面上的进度条僵在那里，
                // 协程既不失败也不成功，`_syncing` 永远为 true，一键下载就此停摆。
                // 那时候 req.timeout 已经设成 20 秒了，但它**没有生效** ——
                // UnityWebRequest 的 timeout 只在「连接建立/传输层超时」时可靠，
                // 一旦连接已经建立、服务端不再吐字节但也不关连接，
                // isDone 就可能永远为 false。服务端是 Python 的
                // ThreadingHTTPServer + HTTP/1.1，连续 84 个请求里出现一个
                // 卡住的 keep-alive 连接是很正常的。
                //
                // 所以这里自己数：连续 _StallSeconds 秒 progress 没有任何增长，
                // 就主动 Abort 并报错。不管 Unity 内部怎么实现，这一段都成立。
                float lastP = -1f;
                float stallFrom = Time.realtimeSinceStartup;
                bool aborted = false;

                while (!op.isDone)
                {
                    float p = req.downloadProgress;
                    if (progress != null) progress(p);

                    // 进度有变化就重置计时；p<0 说明还没开始收数据，也算作「没进展」
                    if (p > lastP + 1e-4f) { lastP = p; stallFrom = Time.realtimeSinceStartup; }

                    if (Time.realtimeSinceStartup - stallFrom > _StallSeconds)
                    {
                        aborted = true;
                        break;
                    }
                    yield return null;
                }

                if (aborted)
                {
                    try { req.Abort(); } catch (Exception) { }
                    if (onError != null)
                        onError("卡住了 · " + Mathf.RoundToInt(_StallSeconds) + "s 没有进展（"
                                + Mathf.RoundToInt(lastP * 100f) + "%）· " + Shorten(url));
                    yield break;
                }

                if (req.result != UnityWebRequest.Result.Success)
                {
                    if (onError != null) onError(Describe(url, req));
                    yield break;
                }

                byte[] data = req.downloadHandler.data;
                if (data == null || data.Length == 0)
                {
                    if (onError != null) onError("内容为空 · " + Shorten(url));
                    yield break;
                }

                if (onText != null)
                {
                    // 用 DownloadHandler 自己解出来的文本，而不是 Encoding.UTF8.GetString ——
                    // 前者会按响应头里的 charset 解码，后者不管中文页面的编码声明。
                    onText(req.downloadHandler.text);
                }
                else if (onData != null)
                {
                    onData(data);
                }
            }
        }

        /// <summary>
        /// 是不是「值得换一个 UA 再试一次」的失败。
        ///
        /// 404 是资源真的不存在（切片的补零规则探错就会撞上），换 UA 也没用，
        /// 重试只会白白多打一轮请求。连接错误和 5xx / 567 才是被拦的表现。
        /// </summary>
        static bool WorthRetry(string err)
        {
            if (string.IsNullOrEmpty(err)) return false;
            if (err.IndexOf("HTTP 404", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (err.IndexOf("HTTP 403", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        /// <summary>
        /// 取字节，带 UA 备胎。成功路径只有一次请求。
        /// </summary>
        static IEnumerator FetchBytes(string url, Action<byte[]> ok, Action<string> fail, Action<float> progress)
        {
            string err = null;
            for (int i = 0; i < UaChain.Length; i++)
            {
                byte[] data = null;
                err = null;
                yield return SendRaw(url, UaChain[i], b => data = b, null, progress, e => err = e);

                if (data != null && data.Length > 0) { ok(data); yield break; }

                if (!WorthRetry(err)) break;
                if (i < UaChain.Length - 1)
                    Debug.LogWarning("[Pano] 请求失败，换 UA 重试：" + url + " · " + err);
            }
            fail(err ?? "未知错误");
        }

        /// <summary>
        /// 取文本，带 UA 备胎。
        /// </summary>
        static IEnumerator FetchText(string url, Action<string> ok, Action<string> fail, Action<float> progress)
        {
            string err = null;
            for (int i = 0; i < UaChain.Length; i++)
            {
                string text = null;
                err = null;
                yield return SendRaw(url, UaChain[i], null, t => text = t, progress, e => err = e);

                if (!string.IsNullOrEmpty(text)) { ok(text); yield break; }

                if (!WorthRetry(err)) break;
                if (i < UaChain.Length - 1)
                    Debug.LogWarning("[Pano] 请求失败，换 UA 重试：" + url + " · " + err);
            }
            fail(err ?? "未知错误");
        }

        /// <summary>
        /// 给请求套上浏览器 UA（Referer 按站点决定）。
        ///
        /// 【为什么必须做 —— 这是 720yun 导入卡住不动的真正原因】
        /// 720yun 对没有浏览器 UA 的请求**直接回 502**：
        ///     curl 不带 UA          → 502（149 字节的错误体）
        ///     curl 带 Mozilla UA   → 200（185 KB 正常页面）
        /// 而 UnityWebRequest 的默认 UA 是 "UnityPlayer/2020.3.x"，
        /// 正好落在被拒的那一类。
        ///
        /// 症状特别隐蔽：切片下载走的是 GetBytes（本来就带 UA），
        /// 所以只有「抓页面」这一步的 GetText 被拒 —— 表现就是
        /// 打开导入面板后一直转圈，什么提示都没有。
        ///
        /// 【Referer 为什么按域名决定】
        /// 实测切片 CDN（*.720static.com）对**没有 Referer** 的请求回 567，
        /// 哪怕 UA 是标准浏览器也一样。720yun 主站要 720yun 的 Referer，
        /// 切片 CDN 要它自己的 origin —— 串了就是 567。
        ///
        /// 【UA 用哪一个】
        /// 默认桌面 Chrome 120（用户指定）。备胎是移动端 Chrome，见 UaDesktop 的注释。
        /// </summary>
        public static void ApplyBrowserHeaders(UnityWebRequest req, string url)
        {
            ApplyBrowserHeaders(req, url, UaDesktop);
        }

        public static void ApplyBrowserHeaders(UnityWebRequest req, string url, string ua)
        {
            if (req == null) return;
            try
            {
                req.SetRequestHeader("User-Agent", string.IsNullOrEmpty(ua) ? UaDesktop : ua);
                req.SetRequestHeader("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                req.SetRequestHeader("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");

                if (string.IsNullOrEmpty(url)) return;

                if (url.IndexOf("720yun.com", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    req.SetRequestHeader("Referer", "https://www.720yun.com/");
                    return;
                }

                // 别的站点：Referer 指向它自己的根
                int s = url.IndexOf("://");
                if (s > 0)
                {
                    int slash = url.IndexOf('/', s + 3);
                    string origin = slash > 0 ? url.Substring(0, slash) : url;
                    req.SetRequestHeader("Referer", origin + "/");
                }
            }
            catch (Exception)
            {
                // 某些平台不允许改这些头 —— 无所谓，试试就得了
            }
        }

        public static IEnumerator GetText(string url, Action<string> ok, Action<string> fail, Action<float> progress = null)
        {
            if (IsLocal(url))
            {
                string path = ToPath(url);
                try
                {
                    if (!System.IO.File.Exists(path))
                    {
                        fail("本地文件不存在 · " + Shorten(url));
                        yield break;
                    }
                    if (progress != null) progress(0.5f);
                    string localText = System.IO.File.ReadAllText(path);
                    if (progress != null) progress(1f);
                    ok(localText);
                }
                catch (Exception e) { fail("本地文件读取失败：" + e.Message); }
                yield break;
            }

            string text = null;
            string err = null;
            yield return FetchText(url, t => text = t, e => err = e, progress);
            if (text == null) { fail(err ?? "未知错误"); yield break; }
            ok(text);
        }

        /// <summary>
        /// 取图并解码成贴图。
        ///
        /// 【为什么不再用 UnityWebRequestTexture】
        /// 它在这台机器上 84 张缩略图**全部**报 "Failed to receive data"
        /// （UnityWebRequest.Result.DataProcessingError），而同样的 URL 从头显上用
        /// curl 取是 200，Mac 上并发 8 路也都是 200 —— 网络和服务器都被排除干净了。
        /// 既然它在这台 Adreno 上就是坏，退回最朴素的路子：自己下载字节、自己解码。
        /// 顺带拿到两个好处：缩略图和大图走同一条代码路径；能自己决定要不要 mipmap。
        ///
        /// 【mipmap 不是可选项，是「转头卡顿」的解药】
        /// 8K 的等距柱状图铺在单眼 1920 宽的屏上，采样缩放比是 4 倍。没有 mipmap 时
        /// GPU 只能取 mip 0，每个像素要采 4×4 个纹素 = 64 字节；双眼 1080p 每帧
        /// 283 MB，60 帧就是 17 GB/s —— Adreno 335 直接饱和。转头时采样点在显存
        /// tile 之间乱跳，命中率进一步崩掉，表现就是「一顿一顿」。
        /// 有了 mipmap，缩小采样自动落到小层级，带宽降到 1/16，尖刺就没了。
        ///
        /// 【代价与取舍】
        /// 生成 mipmap 要求纹理在 CPU 侧可读。Apply(true, true) 的意思是
        /// 「在 GPU 上生成层级并上传，然后把 CPU 副本丢掉」——峰值多占一份内存：
        /// 8K 是 128 MB，G2 的 4 GB 扛得住；16K 是 472 MB，扛不住。
        /// 所以调用方要按尺寸决定要不要 mipmap（见 PanoApp.LoadFlow）。
        ///
        /// 【为什么不用 nonReadable=true】
        /// nonReadable 的纹理没法生成 mipmap，正是要治的病。
        /// </summary>
        public static IEnumerator GetTexture(string url, Action<Texture2D> ok, Action<string> fail,
                                             Action<float> progress = null, bool wantMipmap = true,
                                             Action<byte[]> grabBytes = null)
        {
            // 本地文件：直接读字节再解码，走和 HTTP 完全一样的后半段
            if (IsLocal(url))
            {
                byte[] local;
                try
                {
                    string path = ToPath(url);
                    if (!System.IO.File.Exists(path))
                    {
                        fail("本地文件不存在 · " + Shorten(url));
                        yield break;
                    }
                    if (progress != null) progress(0.3f);
                    local = System.IO.File.ReadAllBytes(path);
                    if (progress != null) progress(0.9f);
                }
                catch (Exception e) { fail("本地文件读取失败：" + e.Message); yield break; }

                if (grabBytes != null) grabBytes(local);

                Texture2D ltex = null;
                string lerr = null;
                if (!Decode(local, wantMipmap, out ltex, out lerr)) { fail(lerr); yield break; }
                if (progress != null) progress(1f);
                ok(ltex);
                yield break;
            }

            byte[] data = null;
            string derr = null;
            yield return FetchBytes(url, b => data = b, e => derr = e, progress);
            if (data == null) { fail(derr ?? "未知错误"); yield break; }

            // 把原始字节交给调用方：这样「顺便存进本地缓存」不需要再下一次网络，
            // 也不会多占一份内存 —— 存的就是刚下载的这一份。
            if (grabBytes != null) grabBytes(data);

            Texture2D tex = null;
            string err2 = null;
            if (!Decode(data, wantMipmap, out tex, out err2)) { fail(err2); yield break; }

            ok(tex);
        }

        /// <summary>
        /// 把一段 JPEG/PNG 字节解成贴图，并把采样参数配好。
        ///
        /// 【为什么抽出来】本地文件和远程下载两条路原来各抄了一遍解码流程，
        /// 任务是把「下载到的字节存进本地缓存」—— 抽出来之后，「存本地」和「解码」
        /// 用的是同一份字节，天然只有一趟下载，也不会出现两处 filterMode 忘了同步。
        ///
        /// 返回 false 时 err 里是可以直接显示给用户的原因。
        /// </summary>
        public static bool Decode(byte[] data, bool wantMipmap, out Texture2D tex, out string err)
        {
            tex = null;
            err = null;
            if (data == null || data.Length == 0) { err = "解码失败：数据为空"; return false; }

            try
            {
                // mipChain 必须跟着 wantMipmap 走：mipChain=false 的纹理调
                // Apply(true, ...) 会直接抛「没有 mip 链可更新」。
                // LoadImage 会按 JPEG 实际尺寸把这块 2×2 的占位纹理撑开。
                tex = new Texture2D(2, 2, TextureFormat.RGBA32, wantMipmap);
                tex.LoadImage(data, false);
            }
            catch (Exception e) { err = "解码失败：" + e.Message; return false; }

            if (tex == null) { err = "解码失败：贴图为空"; return false; }

            try
            {
                // updateMipmaps=true → GPU 上生成层级；makeNoLongerReadable=true → 丢掉 CPU 副本
                tex.Apply(wantMipmap, true);
            }
            catch (Exception e)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
                err = "贴图上传失败：" + e.Message;
                return false;
            }

            // 经度方向必须 Repeat：u 从 1 绕回 0 的那一列，Clamp 会把边缘像素拉成一条竖线。
            // 纬度方向 Clamp：球的两极没有相邻像素，Repeat 会串到对面去。
            tex.wrapModeU = TextureWrapMode.Repeat;
            tex.wrapModeV = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            // 【anisoLevel 只在有 mip 链时才有意义 —— 现在有 mip 了，所以它开始起作用】
            //
            // 各向异性过滤的原理：沿主轴采 N 个点，每个点单独选 mip 层。
            // 没有 mip 链时它退化成「在 L0 上多采几次」，纯烧带宽、零收益，
            // 所以 v1.5x 一直强制 1 —— 那时是对的。
            //
            // v1.57 开了 mip 链，前提翻转：极区切向压缩 87:1、径向只有 1.53，
            // 各向同性 mip 被迫按切向选 L6，把清晰的径向一起抹平 → 「两极糊」。
            // aniso 让切向用高层级（不闪）、径向保低层级（清晰），两个诉求分开。
            // 赤道各向异性比 1.0，aniso 在那里完全不介入，不影响已认可的赤道观感。
            tex.anisoLevel = wantMipmap ? Mathf.Clamp(TuneCfg.Aniso, 1, 16) : 1;

            return true;
        }

        /// <summary>
        /// 取一段原始字节（720yun 的切片就是原始 JPEG 字节）。
        ///
        /// 【为什么自己下字节而不是用 DownloadHandlerTexture】
        /// 见 GetTexture 的注释：UnityWebRequestTexture 在这台机器上 84 张缩略图全部失败。
        /// 而且我们还需要在解码之前先看文件头（FF D8 / FF D9）——
        /// CDN 对不存在的 key 会回 200 + 一段 XML 错误体，只看 HTTP 状态码会误判成成功。
        /// </summary>
        public static IEnumerator GetBytes(string url, Action<byte[]> ok, Action<string> fail,
                                           Action<float> progress = null)
        {
            if (IsLocal(url))
            {
                try
                {
                    string path = ToPath(url);
                    if (!System.IO.File.Exists(path)) { fail("本地文件不存在 · " + Shorten(url)); yield break; }
                    ok(System.IO.File.ReadAllBytes(path));
                }
                catch (Exception e) { fail("本地文件读取失败：" + e.Message); }
                yield break;
            }

            byte[] data = null;
            string err = null;
            yield return FetchBytes(url, b => data = b, e => err = e, progress);
            if (data == null) { fail(err ?? "未知错误"); yield break; }
            ok(data);
        }

        /// <summary>
        /// 诊断回传：把真机上的关键状态发到上传站（8001），这样不必让人抄屏幕上的小字。
        /// 异步、短超时、静默失败 —— 电脑没开机或不在同一 Wi-Fi 都很正常，
        /// 诊断绝不能拖垮渲染，所以这里既不重试也不报错给上层。
        ///
        /// 同时落一份本地文件：写 externalFilePath（/sdcard/Android/data/&lt;pkg&gt;/files），
        /// 那是 adb 和 MTP 都能看到的公共位置。release 包读不到自己的私有目录，
        /// 所以要能被 USB 拉走，文件就必须写在外部存储。
        /// </summary>
        public static IEnumerator PostDiag(string text)
        {
            SaveDiagLocal(text);

            const string url = "http://192.168.1.21:8001/log";
            using (var req = new UnityWebRequest(url, "POST"))
            {
                byte[] body = System.Text.Encoding.UTF8.GetBytes(text);
                req.uploadHandler = new UploadHandlerRaw(body);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "text/plain; charset=utf-8");
                ApplyBrowserHeaders(req, url);
                req.timeout = 3;
                var op = req.SendWebRequest();
                while (!op.isDone) yield return null;
                // 故意不检查 result：诊断失败是本流程里最无所谓的事
            }
        }

        /// <summary>诊断文件在公共目录下的名字，Mac 端按这个名字找最省事。</summary>
        public const string DiagFileName = "dazhuai_diag.txt";

        /// <summary>
        /// 追加一行诊断到本地文件。任何一步失败都静默 —— 写日志失败绝不能让 App 出问题。
        /// </summary>
        static readonly object _diagLock = new object();

        public static void SaveDiagLocal(string text)
        {
            try
            {
                string path = DevicePaths.DiagFilePath(DiagFileName);
                if (string.IsNullOrEmpty(path)) return;

                string line = System.DateTime.Now.ToString("HH:mm:ss") + "  " + text + "\n";

                // 【必须在线程池里写 —— 这是「每 15 秒顿一下」的元凶】
                // 观看态每 15 秒上报一次诊断，原来直接在主线程 new StreamWriter 写 /sdcard。
                // 那条路径走 FUSE，一次 open+write+flush+close 实测 5~30 ms，
                // 正好把一帧顶成 26.7 ms（= 错过一个 vsync），转头时能明显感觉到。
                // 丢给线程池之后主线程零阻塞；加锁是因为同时可能有多条诊断在排队。
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        lock (_diagLock)
                        {
                            using (var sw = new System.IO.StreamWriter(path, true, System.Text.Encoding.UTF8))
                                sw.Write(line);
                        }
                    }
                    catch (Exception) { }   // 诊断写失败绝不能影响渲染
                });
            }
            catch (Exception e)
            {
                Debug.Log("[Pano] 诊断落盘失败: " + e.Message);
            }
        }

        static string Describe(string url, UnityWebRequest req)
        {
            string code = req.responseCode > 0 ? ("HTTP " + req.responseCode) : "无响应";
            string err = string.IsNullOrEmpty(req.error) ? "" : (" · " + req.error);
            return code + err + " · " + Shorten(url);
        }

        /// <summary>错误提示里只留文件名，整条 URL 会把屏幕撑爆。</summary>
        public static string Shorten(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            int i = url.LastIndexOf('/');
            return i >= 0 && i < url.Length - 1 ? url.Substring(i + 1) : url;
        }
    }
}
