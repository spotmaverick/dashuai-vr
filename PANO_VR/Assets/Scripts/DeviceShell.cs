using System;
using UnityEngine;

namespace Pano
{
    /// <summary>
    /// 调 Java 插件去拉起系统全景播放器。
    ///
    /// 【为什么又开一个静态类，不塞进 DeviceClipboard】
    /// 那一个的职责是「读剪贴板」，类名、注释、失败降级策略全是围绕剪贴板写的。
    /// 把「打开外部播放器」混进去，会让那个文件讲两件不相干的事。
    /// 但**底层是同一个 jar、同一个 Java 类**（com.wangguan.pano.PanoClip）——
    /// 多打一个 jar 意味着多一份 class、多一次 DEX 合并，没有理由这么做。
    ///
    /// 【返回值语义】
    /// 空串 = 已成功发出 Intent。非空 = 失败原因，可以直接上屏给用户看。
    /// Java 侧保证永不抛异常、永不返回 null，所以这里不会有 try 之外的意外，
    /// 但编辑器里 Java 类不存在，必须兜住 —— 编辑器里点开一张图不该崩。
    /// </summary>
    public static class DeviceShell
    {
        const string PluginClass = "com.wangguan.pano.PanoClip";

        /// <summary>
        /// 把一张本地图片交给系统全景播放器。
        /// </summary>
        /// <param name="path">图片的绝对路径（必须是真实存在的文件）</param>
        /// <returns>空串表示成功；否则是给用户看的中文原因</returns>
        public static string OpenPano(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "图片路径是空的";

            try
            {
                using (var cls = new AndroidJavaClass(PluginClass))
                {
                    string r = cls.CallStatic<string>("openPano", path);
                    return r ?? "";
                }
            }
            catch (Exception e)
            {
                // 编辑器、或者插件没打进包 —— 都不是致命错误，如实回报就好
                return "插件不可用（" + e.GetType().Name + "）";
            }
        }
    }
}
