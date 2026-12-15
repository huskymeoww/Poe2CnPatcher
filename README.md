# Poe2CnPatcher — 《流放之路2》国际服客户端简体中文汉化工具

面向《流放之路2》简体中文汉化补丁工具，支持自动检测本机国际服与国服客户端路径，复用游戏自带「繁体中文」语言槽位，同步国服简中文本与官方字体，并支持一键还原。

-**禁止售卖，或以任何积分/求关注形式交换本工具**

*****仅将国际服繁体对齐国服简体汉化，无词缀补丁等功能！！******

*****最好自带国服wegame客户端，如无客户端，下载dist中的poe2-cn-source-pack.zip（更新2026/12/11日），由于本人非深度玩家，不保证每次更新能够及时更新简中包，建议自备或看## 常见问题中- **如何把国服数据包拷贝给没装国服的朋友用？**，让别人传你一份****

*****汉化后第一次进游戏有时会默认英文，此时切换繁中仍是英文，只需退出一次游戏，重进后选择繁中，即可简中汉化******

## 主要特性

- **全平台国际服支持**：同时支持 **GGG 官方独立客户端**、**Steam 端** 与 **Epic 端**。
- **多模式支持**：
  - **国服源模式（推荐）**：本机装有 WeGame 国服《流放之路：降临》时自动识别，直接提取国服原版简中词缀、数据表与字体，与国服文案保持一致。
  - **离线模式**：未安装国服时，自动利用国际服内置官简词缀、国服字体配置与术语库生成简体中文补丁。
  - **补丁包模式**：未安装国服时，又想使用国服原版简体汉化，下载poe2-cn-source-pack.zip **[Releases](https://github.com/huskymeoww/Poe2CnPatcher/releases)** 或找使用该工具的其他玩家分享补丁包。
- **保留英文原版**：仅替换「繁体中文」语言槽位，英文原版保持干净，游戏内随时可切回 English。
- **自动备份与一键还原**：首次注入自动备份原版索引与宿主文件至游戏目录 `Poe2CnPatcher.bak\`，随时可一键无损还原。

---

## 简明使用教程

### 第一步：下载与准备

1. 前往本仓库右侧 **[Releases](https://github.com/huskymeoww/Poe2CnPatcher/releases)** 页面，下载最新版本的 **`Poe2CnPatcher.exe`** 放到任意空文件夹中。
2. 如无wegame国服客户端，下载dist中的poe2-cn-source-pack.zip（更新2026/12/11日），与 **`Poe2CnPatcher.exe`** 放在同一文件夹，由于本人非深度玩家，不保证每次更新能够及时更新简中包，建议自备或看## 常见问题中- **如何把国服数据包拷贝给没装国服的朋友用？**，让别人传你一份

### 第二步：构建并注入汉化

1. **完全关闭《流放之路2》游戏客户端及启动器**。
2. 直接**双击运行 `Poe2CnPatcher.exe`**，程序会自动检测本机的国际服与国服客户端路径。
3. 在菜单中输入对应数字并按回车：
   - 本机已安装国服客户端：输入 **`1`** 回车（国服源模式，一键构建并注入，路径提示直接按回车确认即可）。
   - 从本项目dist中或其他人手中获取了`poe2-cn-source-pack.zip`：输入 **`2`** 回车（此时翻译与国服完全相同）
   - 本机仅安装国际服：输入 **`3`** 回车（离线模式，一键构建并注入）。**此时翻译与国服并不一致！！！仅为繁体转换简体，并且可能部分无翻译！！！**
   - 仅需还原为官方原版：输入 **`4`** 回车即可秒级无损还原。

### 第三步：游戏内启用

正常启动游戏，在**登录界面右上角**或 **设置 → 界面 → 语言** 中选择 **「繁體中文」**，界面、技能、词缀与字体即刻显示为简体中文。

---

## 常见问题

- **游戏官方更新后汉化失效怎么办？**
- **小更新**无需更新国服/`poe2-cn-source-pack.zip`,正常让官方启动器完成更新，关闭游戏后再次双击 `Poe2CnPatcher.exe` 选 **`1`** / **`2`**（或 **`3`**）重新注入一次即可。
- **大更新**同步更新国服或`poe2-cn-source-pack.zip`
- **如何把国服数据包拷贝给没装国服的朋友用？**
  在装有国服的电脑上选 **`5`** 导出的国服包（`poe2-cn-source-pack.zip`），放到另一台电脑的 `Poe2CnPatcher.exe` 同级目录或 `dist\` 目录即可自动识别。
- **提示未找到 Oodle 压缩库（`oo2core.dll`）怎么办？**
  程序会自动扫描本机 Steam / Epic / WeGame 等游戏目录中的 `oo2core_8_win64.dll` / `oo2core_9_win64.dll`。若您的电脑上尚未安装包含该文件的游戏，请自行准备一份 64 位 `oo2core_8_win64.dll` 或 `oo2core_9_win64.dll` 放到 `Poe2CnPatcher.exe` 同级目录即可。（ **新版已有内置开源库，无需自带oo2core.dll，但汉化包体会略大** ）

---

## 开源依赖与致谢

本项目的实现依赖以下开源项目与社区贡献，特此致谢：

- **[aianlinb/LibGGPK3](https://github.com/aianlinb/LibGGPK3)**（`LibGGPK3`，AGPL-3.0-or-later）：提供 `Content.ggpk` 容器的底层读写能力。
- **[powzix/ooz](https://github.com/powzix/ooz)**（GPL-3.0）：提供开源 Oodle（Kraken / Mermaid / Selkie / Leviathan）解压算法参考实现，用于零依赖内置开源解压引擎。
- **[poe-tool-dev/dat-schema](https://github.com/poe-tool-dev/dat-schema)**（MIT）：提供社区维护的《流放之路2》`.datc64` 数据表结构定义（`schema.min.json`），用于多语言列精确对齐与跨版本合并。
- **[laisuk/OpenccNet](https://github.com/laisuk/OpenccNet)**（`OpenccNetLib`，MIT）& **[BYVoid/OpenCC](https://github.com/BYVoid/OpenCC)**（Apache-2.0）：提供繁转简及地区词汇转换能力，用于离线模式与新增未译条目的兜底转换。
- **[.NET Runtime](https://github.com/dotnet/runtime)**（MIT）：应用运行时与单文件打包框架。
- 传递依赖组件：**[aianlinb/SystemExtensions](https://github.com/aianlinb/SystemExtensions)**（MIT）。

---

## 免责声明

- 本工具仅修改客户端本地文本与字体配置，不修改任何游戏逻辑、内存或模型特效。
- 修改客户端文件理论上可能违反游戏服务条款（ToS），请仅用于个人学习与本地化体验，使用前请自行评估风险。
