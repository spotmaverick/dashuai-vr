using System;
using System.IO;
using UnityEngine;

namespace Pano
{
    /// <summary>
    /// 解析「设备上 USB 能拉到的目录」。
    ///
    /// 为什么要专门写这个：诊断数据必须落在 adb 和 MTP 都能看到的公共位置，
    /// 否则用户即使连上了线也拉不到任何东西 —— 而这正是排障时最需要的。
    ///
    /// 两条路，按优先级：
    ///   1. Environment.getExternalStorageDirectory() —— Android 官方 API，
    ///      返回 /storage/emulated/0 这类真实公共根目录，是唯一可靠来源。
    ///   2. Application.persistentDataPath —— Unity 在 Android 上通常也指向
    ///      /storage/emulated/0/Android/data/&lt;pkg&gt;/files，作为兜底。
    ///
    /// 注意：Unity 2020.3 没有 Application.externalFilePath / externalDataPath，
    /// 那两个是别处的 API，误用会直接编译失败。
    /// </summary>
    public static class DevicePaths
    {
        /// <summary>外部存储根目录的缓存。查一次就够，别在每条日志里都去问 JNI。</summary>
        static string _root;
        static bool _rootProbed;
        static string _shared;

        /// <summary>
        /// 公共存储根目录，例如 /storage/emulated/0。失败返回 null。
        ///
        /// 【必须用 AndroidJavaClass，不是 AndroidJavaObject】
        /// getExternalStorageDirectory() 是 **static** 方法。用 AndroidJavaObject 去调，
        /// Unity 会把它当成实例方法去找，找不到就抛
        ///   NoSuchMethodError: no non-static method with name='getExternalStorageDirectory'
        /// 而真正调用 static 方法要用 AndroidJavaClass.CallStatic。
        /// 这个坑很隐蔽：异常被吞掉之后 Application.persistentDataPath 恰好也是
        /// /storage/emulated/0/Android/data/&lt;pkg&gt;/files，路径照样对，
        /// 于是问题表现为「日志里每次都报取根目录失败」，白花 CPU 还刷屏。
        /// </summary>
        public static string ExternalRoot()
        {
            if (_rootProbed) return _root;
            _rootProbed = true;

            try
            {
                using (var env = new AndroidJavaClass("android.os.Environment"))
                {
                    using (AndroidJavaObject dir = env.CallStatic<AndroidJavaObject>("getExternalStorageDirectory"))
                    {
                        if (dir != null)
                        {
                            string p = dir.Call<string>("getAbsolutePath");
                            if (!string.IsNullOrEmpty(p))
                            {
                                _root = p;
                                return _root;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                // JNI 在引擎尚未完全就绪时可能不可用。这里必须吞掉所有异常：
                // 拿不到路径只是诊断文件换个地方写，绝不能影响 App 启动。
                Debug.Log("[Pano] 取外部存储根目录失败(已忽略): " + e.GetType().Name + " " + e.Message);
            }
            return null;
        }

        /// <summary>
        /// 诊断文件所在目录。优先 /storage/emulated/0/Android/data/&lt;pkg&gt;/files
        /// （这是 adb pull 和 MTP 都能看到的位置），拿不到就退到 persistentDataPath。
        ///
        /// 【结果必须缓存】原来这里每次调用都做一遍「建目录 → 写探针文件 → 删探针文件」，
        /// 而 LogCapture 每写一条日志就要问一次路径 —— 一条日志三次文件操作，
        /// 转头时的卡顿尖刺就是这么来的。目录建好就一直是好的，查一次够了。
        /// </summary>
        public static string SharedFilesDir()
        {
            if (_shared != null) return _shared;

            string root = ExternalRoot();
            if (!string.IsNullOrEmpty(root))
            {
                try
                {
                    string pkg = Application.identifier;   // com.wangguan.pano
                    string dir = Path.Combine(root, "Android", "data", pkg, "files");
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    // 写一个探针确认真的可写，而不是只看目录建成了
                    string probe = Path.Combine(dir, ".probe");
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                    _shared = dir;
                    return _shared;
                }
                catch (Exception e)
                {
                    Debug.Log("[Pano] 公共目录不可用，退回 persistentDataPath: " + e.Message);
                }
            }

            try
            {
                string dir = Application.persistentDataPath;
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                _shared = dir;
                return _shared;
            }
            catch { return null; }
        }

        /// <summary>诊断文件完整路径。</summary>
        public static string DiagFilePath(string fileName)
        {
            string dir = SharedFilesDir();
            if (string.IsNullOrEmpty(dir)) return null;
            return Path.Combine(dir, fileName);
        }
    }
}
