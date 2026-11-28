package com.wangguan.pano;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.os.StrictMode;
import android.text.Spanned;

import java.io.File;

/**
 * 两个能力：
 *   1. read()      —— 读系统剪贴板
 *   2. openPano()  —— 把一张本地全景图交给系统全景播放器
 *
 * ============================================================
 * 一、为什么要读剪贴板（read）
 * ============================================================
 *
 * C# 侧的写法是这样：
 *     using (var item = clip.Call<AndroidJavaObject>("getItemAt", 0)) {
 *         string text = item.Call<string>("coerceToText", activity);
 *     }
 *
 * 实机跑出来是**进程直接崩溃**（不是 C# 异常，catch 不住）：
 *     signal 11 (SIGSEGV) ... art::JNI::GetStringChars+752
 *     fault addr 0x12d80000
 * 每次启动崩一次，三次的地址完全相同。
 *
 * 根因在返回类型上：clipboard.Item.coerceToText() 的**声明返回类型是
 * java.lang.CharSequence（接口）**，实际对象是 android.text.SpannedString。
 * Unity 2020.3 的 Call<string> 一律按 java.lang.String 去取字符
 * （JNI GetStringChars），碰到 CharSequence 的实现类就踩进 ART 内部的坑，
 * 拿到野指针直接段错误。
 *
 * 反证：同样用 Call<string> 调 getAbsolutePath()（返回类型就是
 * java.lang.String）一直好好的 —— 所以问题不在「Call<string> 本身」，
 * 而在「返回的是 CharSequence」。
 * （javap android.jar 也印证了：coerceToText 的签名就是 CharSequence。）
 *
 * 【这里的做法】
 * 把整段取值逻辑关进 Java：
 *   1. 全部 try/catch Throwable，Java 侧不可能抛到 Unity；
 *   2. 用 getText() 取 CharSequence（拿不到再 coerceToText 兜底），
 *      最后 toString() 落成**标准 java.lang.String**；
 *   3. **永远不返回 null**（读不到就返回空串）—— Unity 拿到的一定是合法 jstring。
 * Unity 侧只剩一次 CallStatic<string>("read")，返回标准 String，ART 取字符不会出事。
 *
 * ============================================================
 * 二、为什么要走系统播放器（openPano）
 * ============================================================
 *
 * 【需求】全景模式放弃自渲染，交给系统全景播放器（PICO 相册自带的那个）。
 *
 * 【为什么必须在 Java 里发这个 Intent】
 * 我们的 targetSdkVersion 是 29（Unity 2020.3 默认）。从 targetSdk >= 24 的
 * 应用里发出带 file:// URI 的 Intent，系统会抛
 *     android.os.FileUriExposedException: file:///... exposed beyond app through Intent.getData()
 * 这是 StrictMode 的 VmPolicy 里 detectFileUriExposure() 那个检测干的。
 *
 * 官方推荐是改用 FileProvider + content://。但这条路在我们这里有两个坑：
 *   1) 要往 AndroidManifest 里注册 provider（本工程没有自定义 manifest，
 *      Unity 每次构建都会用模板重新生成，加进去很脆）；
 *   2) 目标播放器 com.picovr.gallery_local 是 sharedUserId=android.uid.system
 *      的系统应用，它读 content:// 时走的是我们 provider 的 grant，
 *      行为不如「直接用 file:// 让 system 自己去 open」那么确定。
 *
 * 所以选择在 Java 侧把 VmPolicy 换成一份**不含 detectFileUriExposure** 的：
 *     StrictMode.setVmPolicy(new StrictMode.VmPolicy.Builder().build());
 * 空 Builder 建出来的 policy 不含任何检测项，startActivity 不再被拦。
 * 副作用是把几个调试用的内存泄漏检测也关掉了 —— 对 release 包没有任何影响
 * （本来那些检测在 release 里也不报错，只是打日志）。
 *
 * 【为什么先试显式组件】
 * 隐式 Intent（只要 ACTION_VIEW + image/jpeg）在 PICO 上实测也能解析到
 * com.picovr.gallery_local/.UnityActivity，但这依赖「系统里只有它一家注册」。
 * 用户装了第三方看图应用之后就可能弹选择框，头显上没有鼠标，弹出选择框
 * 等于卡死。所以先钉死组件名，抛异常（被改名/被精简）再退回隐式。
 *
 * 【返回值约定】
 * 成功返回空串 ""，失败返回一句中文原因。永远不抛异常、永远不返回 null。
 * Unity 侧拿到空串才算成功 —— 这样「静默失败」不可能发生。
 */
public class PanoClip {

    /** 读剪贴板第一项的文本。读不到返回空串（绝不返回 null）。 */
    public static String read() {
        try {
            Activity act = currentActivity();
            if (act == null) return "";

            ClipboardManager cm =
                    (ClipboardManager) act.getSystemService(Context.CLIPBOARD_SERVICE);
            if (cm == null) return "";

            ClipData cd = cm.getPrimaryClip();
            if (cd == null || cd.getItemCount() == 0) return "";

            ClipData.Item it = cd.getItemAt(0);
            if (it == null) return "";

            // 纯文本优先。剪贴板里放的是链接时这里直接命中。
            CharSequence cs = it.getText();
            if (cs == null) {
                // 非纯文本（比如只有一个 Uri）时让系统自己转，
                // 在 Java 侧调用是安全的 —— 危险的是让 Unity 去取这个 CharSequence。
                cs = it.coerceToText(act);
            }
            if (cs == null) return "";

            String s = cs.toString();
            return s == null ? "" : s;
        } catch (Throwable t) {
            // 剪贴板读不到只是少一个来源，绝不能让 App 崩
            return "";
        }
    }

    /** 系统全景播放器的组件（PICO G2 固件里是这个）。 */
    private static final String PLAYER_PKG = "com.picovr.gallery_local";
    private static final String PLAYER_ACT = "com.picovr.gallery_local.UnityActivity";

    /**
     * 把一张本地图片交给系统全景播放器。
     *
     * @param path 图片的绝对路径（必须是本进程可读的真实文件）
     * @return 空串 = 已成功拉起；非空 = 失败原因（中文，可直接上屏）
     */
    public static String openPano(String path) {
        try {
            if (path == null || path.length() == 0) return "路径为空";

            File f = new File(path);
            if (!f.exists()) return "文件不存在";
            if (f.length() <= 0) return "文件是空的";

            Activity act = currentActivity();
            if (act == null) return "拿不到当前 Activity";

            // 关键一步：换成不含 file:// 暴露检测的 VmPolicy。
            // 说明见类注释第二节。
            try {
                StrictMode.setVmPolicy(new StrictMode.VmPolicy.Builder().build());
            } catch (Throwable ignore) {
                // 某些 ROM 上可能受限，失败也让下面的 startActivity 试一次
            }

            Uri uri = Uri.fromFile(f);
            Intent base = new Intent(Intent.ACTION_VIEW);
            base.setDataAndType(uri, "image/jpeg");
            base.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);

            // ① 先钉死组件
            try {
                Intent explicit = new Intent(base);
                explicit.setComponent(new ComponentName(PLAYER_PKG, PLAYER_ACT));
                act.startActivity(explicit);
                return "";
            } catch (Throwable t1) {
                // 播放器被改名/精简/禁用 —— 落到隐式
            }

            // ② 退回隐式解析
            try {
                act.startActivity(base);
                return "";
            } catch (Throwable t2) {
                return "没有能打开全景的应用（" + t2.getClass().getSimpleName() + "）";
            }
        } catch (Throwable t) {
            return "打开失败：" + t.getClass().getSimpleName();
        }
    }

    /**
     * 取当前 Activity。
     *
     * 用反射而不是直接写 com.unity3d.player.UnityPlayer：
     * 编译时只需要 android.jar，不必把 Unity 的 classes.jar 拖进依赖，
     * 也不会因为 Unity 升级换了内部类名就编不过。
     */
    private static Activity currentActivity() {
        try {
            Class<?> c = Class.forName("com.unity3d.player.UnityPlayer");
            return (Activity) c.getField("currentActivity").get(null);
        } catch (Throwable t) {
            return null;
        }
    }
}
