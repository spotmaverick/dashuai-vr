using System;
using UnityEngine;

namespace Pano
{
    /// <summary>
    /// 读 Android 剪贴板。
    ///
    /// 【为什么需要它】
    /// 720yun 的作品 ID 是 11 位随机串（e9vknl7ygfh 这种），头显上没有键盘，
    /// 让用户用遥控器一个字符一个字符敲进去是不现实的。两条可行的路：
    ///   ① 手机上复制好链接，切到头显里从剪贴板粘过来；
    ///   ② 电脑上打开网页提交链接，头显去取。
    /// 这一条负责第 ① 条。
    ///
    /// 【为什么必须走 Java 插件，不能在 C# 里直接读】
    /// 原来的 C# 实现是这样：
    ///     using (var item = clip.Call<AndroidJavaObject>("getItemAt", 0)) {
    ///         string text = item.Call<string>("coerceToText", activity);
    ///     }
    /// 实机跑出来是**进程直接崩溃**（C# 的 try/catch 抓不住，因为崩在 native 层）：
    ///     signal 11 (SIGSEGV) ... art::JNI::GetStringChars+752
    ///     fault addr 0x12d80000
    /// 每次启动崩一次，三次崩溃的地址完全相同。
    ///
    /// 根因是返回类型：clipboard.Item.coerceToText() 的**声明返回类型是
    /// java.lang.CharSequence（接口）**，实际对象是 android.text.SpannedString。
    /// Unity 2020.3 的 Call&lt;string&gt; 一律按 java.lang.String 取字符
    /// （JNI GetStringChars），碰到 CharSequence 的实现类就踩进 ART 内部的坑。
    /// 反证：同样用 Call&lt;string&gt; 调 getAbsolutePath()（返回类型就是
    /// java.lang.String）一直没出问题 —— 问题不在「Call&lt;string&gt; 本身」，
    /// 而在「返回的是 CharSequence」。
    ///
    /// 所以取值逻辑整个搬进了 Java（见 tools/android/PanoClip.java）：
    /// 那边先 toString() 落成标准 java.lang.String，再交给 Unity，
    /// 拿到的保证是合法 jstring。Unity 这边只剩一次 CallStatic&lt;string&gt;。
    ///
    /// 编辑器里 Java 类不存在，异常全部吞掉返回 null —— 头显上读不到剪贴板
    /// 只是少一个来源，不该让 App 出问题。
    /// </summary>
    public static class DeviceClipboard
    {
        /// <summary>Java 插件的全限定类名。源码在 tools/android/PanoClip.java。</summary>
        const string PluginClass = "com.wangguan.pano.PanoClip";

        /// <summary>插件是否可用。首次失败后就不再试，免得每次开面板都白跑一次 JNI。</summary>
        static bool _available = true;

        /// <summary>
        /// 插件当前是否可用。第一次调用之后才有意义。
        /// 启动自检会先读一次剪贴板，用它来判断插件有没有被正确打进包里。
        /// </summary>
        public static bool PluginAvailable { get { return _available; } }

        public static string Read()
        {
            if (!_available) return null;

            try
            {
                using (var cls = new AndroidJavaClass(PluginClass))
                {
                    // 插件保证永不返回 null：读不到就是空串。
                    string text = cls.CallStatic<string>("read");
                    if (string.IsNullOrEmpty(text)) return null;
                    return text.Trim();
                }
            }
            catch (Exception e)
            {
                // 插件没打进包、类名写错、或者引擎还没就绪 —— 都归到这里。
                // 只提示一次，之后静默降级，免得反复刷屏。
                _available = false;
                Debug.Log("[Pano] 剪贴板不可用（已降级为仅网页端）：" + e.GetType().Name + " " + e.Message);
                return null;
            }
        }
    }
}
