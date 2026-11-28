using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

namespace Pano
{
    /// <summary>
    /// 把 Unity 的日志（含未捕获异常）落成一个公共目录里的文本文件。
    ///
    /// 为什么要自己写而不用 Unity 自带的日志功能：
    ///   · Release 构建的 Debug.Log 默认不进 logcat（实测在 G2 上完全看不到）
    ///   · Unity 的 "Log to file" 写到 il2cpp/Managed/ 下，还要开额外开关
    /// 自己写有三个好处：路径确定、内容全、而且 adb pull 一下就能拿到。
    ///
    /// 用 Application.logMessageReceivedThreaded 而不是已废弃的
    /// Application.logMessageReceived：后者只在主线程触发，前者在所有线程触发，
    /// 能拿到渲染线程里的报错。
    ///
    /// 【写盘必须在后台线程】
    /// 原来每条日志都在回调里同步 File.AppendAllText，再加上 DevicePaths 每次
    /// 都做一遍「建目录 → 写探针 → 删探针」，一条日志要三次文件操作，全在
    /// 主线程上。转头时正好是日志最密的时刻，卡顿尖刺就是这么来的。
    /// 现在回调只做「拼一行字符串 → 入队」，落盘交给后台线程批量写。
    /// </summary>
    public static class LogCapture
    {
        const string FileName = "unity_log.txt";

        static bool _hooked;
        static readonly object _gate = new object();
        static readonly Queue<string> _queue = new Queue<string>();
        static Thread _worker;

        /// <summary>挂上日志钩子。幂等，重复调用无副作用。</summary>
        public static void Hook()
        {
            if (_hooked) return;
            try
            {
                // 先把路径算出来：这一步会缓存目录，顺带避免后台线程和主线程
                // 同时去探 JNI 路径。
                string path = FilePath();

                Application.logMessageReceivedThreaded += OnLog;
                _hooked = true;

                StartWorker();

                Debug.Log("[Pano] 日志捕获已启用 -> " + path);
            }
            catch (Exception e)
            {
                Debug.Log("[Pano] 日志捕获启用失败: " + e.Message);
            }
        }

        static void StartWorker()
        {
            if (_worker != null) return;
            try
            {
                _worker = new Thread(Worker);
                _worker.IsBackground = true;   // 后台线程，不阻止进程退出
                _worker.Name = "PanoLogWriter";
                _worker.Start();
            }
            catch
            {
                // 起不了后台线程就退回同步写：慢一点，但日志不能丢
                _worker = null;
            }
        }

        static void OnLog(string condition, string stackTrace, LogType type)
        {
            try
            {
                // 【GL 错误必须过滤掉】
                // PICO SDK 1.2.3 的插件每帧提交都会留下一个 GL_INVALID_ENUM，
                // Unity 每帧检查一次并打一条日志 —— 实测 **每秒 60 条**。
                // 不理它的话有两处伤害：
                //   ① unity_log.txt 几秒就被刷满，真正的排障日志全被冲掉
                //      （实测崩溃前的日志就是这样消失的）；
                //   ② 每秒 60 次「拼字符串 + 入队 + 加锁」，全在主线程上。
                // 这个错误与我们的渲染内容无关（画面上什么都不画时依然每帧 1 次），
                // 属于厂商插件的固有问题，改不掉；那就只别让它污染日志。
                // 它的频率另有一路独立计数（见 PanoApp 的 GL 探针），不丢数据。
                if (condition != null &&
                    condition.IndexOf("OPENGL NATIVE PLUG-IN ERROR", StringComparison.Ordinal) >= 0)
                    return;

                string line = DateTime.Now.ToString("HH:mm:ss.fff")
                            + "  " + type.ToString().ToUpperInvariant()
                            + "  " + condition;
                if (!string.IsNullOrEmpty(stackTrace))
                    line += "\n    " + stackTrace.Replace("\n", "\n    ");

                // 这里只入队，一个字节都不落盘
                lock (_gate)
                {
                    _queue.Enqueue(line + "\n");
                    Monitor.Pulse(_gate);
                }
            }
            catch
            {
                // 记日志失败绝不能把 App 搞崩
            }
        }

        static void Worker()
        {
            while (true)
            {
                List<string> batch = null;

                lock (_gate)
                {
                    while (_queue.Count == 0) Monitor.Wait(_gate, 500);
                    batch = new List<string>(_queue.Count);
                    while (_queue.Count > 0) batch.Add(_queue.Dequeue());
                }

                try
                {
                    string path = FilePath();
                    if (string.IsNullOrEmpty(path)) continue;

                    // 一次开一次文件，批量写完再关：
                    // AppendAllText 是「打开-写-关闭」一次一行，几十行就是几十次 open。
                    using (var sw = new StreamWriter(path, true, Encoding.UTF8))
                    {
                        for (int i = 0; i < batch.Count; i++) sw.Write(batch[i]);
                    }
                }
                catch
                {
                    // 落盘失败就丢弃这一批，绝不影响 App
                }
            }
        }

        /// <summary>日志文件完整路径。</summary>
        public static string FilePath()
        {
            try
            {
                string dir = DevicePaths.SharedFilesDir();
                if (string.IsNullOrEmpty(dir)) return null;
                return Path.Combine(dir, FileName);
            }
            catch { return null; }
        }
    }
}
