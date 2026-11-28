# 大帅VR · WebXR 网页版

不装 App、直接在头显浏览器里看全景的第二条路线。和原生 App（`DashuaiVR.apk`）用的是
**同一批服务器场景**（`manifest.json`，84 个），但渲染跑在浏览器里，零安装、点开即用。

## 打开方式（两个硬条件，缺一不可）

1. **浏览器**：必须用 **Firefox Reality** 或 **Wolvic（Pico G2 移植版）**。
   G2 4K 官方资料明确列出 `Firefox Reality Browser (WebXR)`；自带浏览器没有 WebXR，
   点了「进入 VR」只会提示不支持。社区有非官方 Wolvic G2 移植（GeckoView 128 +
   legacy PicoVR 后端，支持 3DoF 头追与手柄）。
2. **地址必须 HTTPS**：`https://192.168.1.21:8443/pano/xr.html`
   WebXR 要求安全上下文，`http://192.168.1.21:8000/...` 下 `navigator.xr` 根本不存在。
   8443 的证书是自签的（SAN 含 `192.168.1.21`），第一次打开会告警，选"继续/信任"即可。

总下载页 `http://192.168.1.21:8000/` 上也有直达链接（绝对 https 地址）。

## 怎么用

- 打开后是 2D 画廊（84 张卡片，桌面鼠标/头显手柄光标都能点）；
- 点一张场景 → 自动载入 8K 档（按 `MAX_TEXTURE_SIZE` 过滤档位，默认 8K）；
- 底部「8K / 4K / 1K」可切档位；
- 点「进入 VR」→ 进入 WebXR 沉浸会话，世界固定全景球，头转即视角；
- **扳机**：切下一张场景；**退出**：用浏览器的系统返回/退出手势。

## 技术要点（都是踩过的坑）

- **零外部依赖**：原生 WebGL + WebXR Device API，不加载 three.js —— 一体机上 CDN 经常失败。
- **方向**：物体空间顶点烘 UV（`u = atan2(x,z)/2π+0.5`，左手系），片元只做一次纹理采样。
  和原生 App 的 `Pano360.shader` 一致；`atan2(z,x)`（three.js 右手系写法）会整体镜像。
- **Cull Off**：从球心看可见面是背面三角形，关剔除（Unity 版 Cull Front 剔错全黑是前车之鉴）。
- **WebGL2 优先**：全景图 7680×3840 是 NPOT，WebGL1 下 NPOT 纹理用 `REPEAT` 会变
  incomplete texture、采样全黑（表现为"球没画出来"）。WebGL2 支持 NPOT REPEAT；
  WebGL1 回退时把 wrap 降为 CLAMP_TO_EDGE。
- **换图删旧纹理**：`deleteTexture(old)`，不然第二张就 OOM。
- **手柄指向轴**：默认 +Y（G2 杆身轴线），2.5 s 窗口六轴投票自校准；
  状态行显示校准结果。和原生 App v1.4 同一套逻辑。
- **XR 双眼**：每帧整屏 clear 一次，逐眼设 viewport（不能每眼 clear，否则第二只眼擦掉第一只）。

## 与原生 App 的差异

| | WebXR 版 | 原生 App |
|---|---|---|
| 安装 | 无需 | 18.4 MB APK |
| 浏览器 | 必须 Firefox Reality / Wolvic | 无 |
| 协议 | WebXR（浏览器 XR 合成器） | PICO Legacy SDK / MultiPass |
| 手柄选图 | 扳机切下一张 | 六轴射线悬停选取 + 扳机打开 |
| 常驻 HUD | 无（画廊是进 XR 前的 2D 页） | 无 |
| 性能 | 受浏览器开销影响，略低 | 原生最优 |

对全景播放器这种负载，WebXR 版足够；对帧率/手柄精度有硬要求时仍推荐原生 App。

## 验收状态（Mac 无头显，桌面 CDP 验证）

- HTTPS 8443 页面正常加载，84 个场景、84 张缩略图全显示；
- 选图后 8K 纹理 7680×3840 解码并上传成功；
- 全景球渲染出真实画面（树林/草坪/天空），无黑屏/洋红/镜像；
- 模拟转头后画面差异 56.3/255 → 球世界固定、方向映射正确；
- WebXR 沉浸会话路径（双眼 framebuffer / 手柄射线）**只能实机验证**。
