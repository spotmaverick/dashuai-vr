# v1.67 交付概览

**版本** `1.67` / `versionCode 68`　**状态** 已构建、已安装到头显
**产物** `app/apk/DashuaiVR.apk`（134.2 MB，0 errors / 6 warnings）

---

## 前两版为什么都错

| 版本 | 姿态源 | 摆法 | 用户反馈 |
|---|---|---|---|
| v1.65 | `cam.transform.forward` | `+f` | 后脑勺 |
| v1.66 | `cam.transform.forward` | `-f` | 后脑勺 |

**互为反向仍错**——这排除了「符号写反」。真正的问题是姿态源本身就是错的。

决定性证据：应用启动时画布固定在世界 +Z 5.5，你一直能正常看到并操作它（下载、删除都验证过），
说明 +Z 就是你面朝的方向。v1.66 那次日志里 `cam.forward ≈ +Z`，本来是对的，
我却用 `-f` 把它摆到了 -Z，正好是后脑勺。

**根因**：`cam.transform.forward` 是脚本层姿态（HeadPose 写进 localRotation 的值），
而真正渲染用的是 SDK 在合成层算出的**立体视图矩阵**。从系统播放器返回后 Activity 重建、
XR 输入源重枚举，两者可以差任意角度——所以 `+f`、`-f` 都是围绕一根错误的轴在转。

## 改动

`Gallery.AlignToView()` 改用渲染矩阵取姿态：

```csharp
Matrix4x4 eye = cam.GetStereoViewMatrix(Camera.StereoscopicEye.Left).inverse;
Vector3 eyeFwd = eye.GetColumn(2);   // 渲染前向
```

位置和朝向恢复 `+f`，与「启动时 identity + 位于 +Z」的已知正常基准一致。
工程里 `IpdText()` 早已用同一支 API 量眼距（60+ mm，确认双目有效），这条路是通的。
取不到矩阵时 try/catch 兜底退回 `cam.forward`，不会出现 NaN。

**日志现在同时打印两套 yaw**：

```
[Pano] GAL-ALIGN · 脚本Yaw=... 渲染Yaw=... 画布Yaw=...
```

万一还不对，这两个数的差值能直接定位，不用再试符号。

**影响范围**：`AlignToView` 全局只有一处调用（从播放器返回）。启动时画布位置走
`Gallery.Build()` 固定摆放，不经过此函数，不受影响。

## 验证

`tools/verify_align.py` 已同步为 `+f` 几何，PASS：全周距离恒 5.500 m、朝向误差恒 0°、
摆好后转头位移恒 0。包内新字段 `脚本Yaw`/`渲染Yaw` 均已确认。

## 请戴头显确认

1. 打开全景 → 返回 → 画布在**当前视线正前方**；
2. 播放器里转身 180° → 返回 → 画布仍在眼前；
3. 返回后转头 → 画布停在原处。

若仍不对，把 `GAL-ALIGN` 那行的**脚本Yaw**和**渲染Yaw**两个数给我。

---

详细技术说明见 `.workbuddy/artifacts/v167-对齐改用渲染矩阵姿态.md`。
