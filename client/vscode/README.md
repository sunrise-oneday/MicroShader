# Unity Shader LSP (MicroShader)

> Unity ShaderLab / HLSL 的**即时诊断、智能补全与跨文件跳转**扩展。
> 服务端是原生 AOT 编译的 exe（自带 DXC 编译器）—— **不需要装 .NET、不需要联网、安装即用**。

## 能做什么

| 能力 | 说明 |
| :--- | :--- |
| **即时诊断** | 打字停顿 300 ms 自动诊断你正在改的那个 Pass；`Ctrl+S` 按全文件所有 Pass 诊断。错误来自真实 DXC 编译，不是正则猜测。被 include 的头文件修好后，引用它的文件上红线会自动消失。 |
| **URP 路径穿透** | 直接理解 `#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"`，覆盖 5 类包来源 + 4 条 include 规则。 |
| **精确坐标归属** | 外部头文件里的报错会重映射回你自己的 `#include` 那一行，消息以「头文件错误: [文件:行]」标明真正出处，并附一条跳到出错位置的关联链接。 |
| **智能补全** | 结构体成员（字段与方法，方法带完整签名）、内建向量分量、文档内符号、宏（`#define`，含 include 链里的）、include 链里的类型、函数与结构体（如 `TransformObjectToHClip`）、引擎内置 uniform。编辑中新写的 `#include` 无需保存即生效。 |
| **ShaderGraph 自定义函数** | 给 ShaderGraph 的 Custom Function 写的 `.hlsl` 片段不用手写 include：`UnityTexture2D` / `UnitySamplerState` 等槽位类型、它们的成员（`texelSize` / `scaleTranslate` / `samplerstate`）、整族 `SAMPLE_TEXTURE2D_*` 采样宏（含 `_GRAD` / `_BIAS`）都能补出来，候选说明标「ShaderGraph 注入」。普通 `.shader` 与头文件不受影响。 |
| **签名帮助** | 敲 `(` 或 `,` 时显示函数签名并高亮当前参数位置，覆盖本文件函数、include 链里的 URP 函数与结构体成员方法（含 ShaderGraph 隐式上下文里的 `UnityTexture2D.Sample`）。宏只给名字、不给签名。 |
| **Unity 命名约定补全** | `CBUFFER_START(` 里补 Unity 的缓冲区名（如 `UnityPerMaterial`），`SAMPLER(` 里补采样器名；写过 `TEXTURE2D(_MainTex)` 之后，补 `_MainTex_ST` / `_MainTex_TexelSize` 这类由 Unity 运行时提供的纹理派生名。 |
| **跳转与大纲** | `F12` 跨 include 穿透跳定义；`#include` 变成可点超链接；大纲 / 面包屑；折叠范围 —— 粘滞滚动窗口的模型设为 `foldingProviderModel` 后按结构显示（见下）。裸 `.hlsl` 文件（没有 ShaderLab 包裹的片段）里本文件的函数与结构体字段同样能跳。 |
| **标签语义校验** | ShaderLab 的 `Tags` / `LightMode` / `RenderPipeline` 拼写与取值校验（`SLxxxx`）。 |
| **计算着色器 `.compute`** | 打开 `.compute` 直接可用：每条 `#pragma kernel` 各生成一个 `cs_6_0` 编译单元，多 kernel 文件逐个检查；缺 `#pragma kernel` 报 `CS0101`。补全 `RW*` / `RasterizerOrdered*` 资源类型、`Interlocked*` 与屏障函数、`SV_DispatchThreadID` 等线程语义、`groupshared` / `numthreads`；`#pragma kernel ` 之后直接补本文件函数名，`F12` 能跳到 kernel 函数与结构体字段。 |
| **可选：Unity 桥接** | 装一个 Editor 脚本后，诊断会用上 Unity 编辑器**实测**的全局宏与关键字状态。不装也能用。 |

> **粘滞滚动窗口**：把 `editor.stickyScroll.defaultModel` 设为 `foldingProviderModel` 后，粘滞条目使用本扩展的折叠范围（`Shader` → `SubShader` → `Pass` → 程序块 → 函数 / `#if`），控制流不会进入列表。按语言加即可，例如 `"[shaderlab]": { "editor.stickyScroll.defaultModel": "foldingProviderModel" }`。

## 前置条件

- **Windows x64** —— 服务端与 DXC 都是 Windows 原生二进制。
- **不需要** .NET 运行时。
- **不需要**联网。
- **不需要**装 Unity 官方扩展或任何桥接脚本 —— 桥接是可选增强。
- **不需要** Unity 编辑器处于打开状态 —— 诊断、补全、跳转、标签校验都只读磁盘上的工程文件；
  编辑器开着（并装了桥接）只是能让宏与关键字状态更贴近实测值。

## 安装

**方式一：从 vsix 安装（离线可用）**

```powershell
code --install-extension <路径>\microshader-unity-shader-lsp-<版本>.vsix --force
```

扩展 ID 是 `microshader.unity-shader-lsp`。装完**重新加载窗口**（`Ctrl+Shift+P` → `Developer: Reload Window`）。

**方式二：从源码一键打包并安装**

```powershell
pwsh -File scripts\package-vsix.ps1 -Install
```

## 在 AwA Code 上使用

AwA Code **0.1.25 及以上**已原生支持第三方扩展的 TextMate 语法和原生 LSP 托管。本扩展采用**双入口标准 VSIX**：同一个包在 VS Code 里走 `main`（`vscode-languageclient`），在 AwA Code 里自动优先走包内附带的原生桥（`awa.nativeMain`）调用 AwA 原生 LSP 客户端，同时通过 `contributes.languages` / `contributes.grammars` 注册自己的 ShaderLab 语言与语法高亮。

### 安装步骤（无需脚本、无需 Node.js、不改 settings.json）

1. 在 AwA Code 中打开扩展面板 → 右上角「更多操作...」→「从 VSIX 安装...」，选择 `.vsix` 文件（也可用 `-user-data-dir` 隔离不同配置）。
2. AwA 默认将本地 VSIX 装为禁用状态。在「已安装」中找到 **Unity Shader LSP (MicroShader)**，点击「信任并启用」，并在弹窗中确认包摘要后点「确认信任并启用」。
3. 确保工作区文件夹已信任（工作区未信任时 AwA 不会启动 LSP），打开任意 `.shader` 文件即可。
4. 升级扩展版本后，AwA 会因包 SHA-256 变化要求重新「信任并启用」，属于正常安全机制。

### 原生效果与说明

- **语言与高亮**：状态栏语言模式为「Unity ShaderLab」（`shaderlab`），由我们自己的 `source.shaderlab` TextMate 语法着色（包含 ShaderLab 外壳规则与 `HLSLPROGRAM`/`CGPROGRAM` 内嵌完整 HLSL 规则），不再借用 `cpp`。
- **语言服务**：原生桥在激活时向 AwA 注册包内 `bin/UnityShaderLsp.exe`（声明支持语言 `shaderlab` / `UnityShader` / `hlsl`），AwA 原生 LSP 客户端负责拉起进程、传递文档和推送诊断，无需外部 Node.js 环境，也不会写 `awacode.languageServers` 或 `files.associations`。
- **重启服务端与状态栏（重要）**：原生桥模式下 JS 入口不会激活，所以右下角**不会出现**「MicroShader: 就绪」状态栏项，`MicroShader: 诊断 / 重启 / 打开日志` 这几个由 JS 注册的命令也不会生效，这是预期现象。需要重启服务端时，在命令面板执行 AwA 内置的 **「语言服务器: 重启语言服务器」**（`workbench.action.restartLanguageServers`），它会连同原生桥注册的 MicroShader 服务端一起重启；查看运行与语法注册日志请到输出面板的「扩展宿主」「语言服务」频道。
- **启动参数与工程根**：原生桥模式下服务端使用包内内置二进制和默认启动参数（工程根通过标记文件 `ProjectSettings/ProjectVersion.txt` 自动就近定位，并作为服务端工作目录）。`microshader.serverPath`、`microshader.braceStyle`、`microshader.analysisDebounceMs`、`microshader.maxCompileThreads`、`microshader.syncIncludeFallbackFiles`、`microshader.attachForeignLanguages` 这些设置只在 VS Code（JS 客户端模式）下由扩展读取并转成启动参数，在 AwA 原生桥模式下**不会**传给服务端，修改它们并重启服务端也不会改变参数；默认参数已覆盖常规使用。`microshader.braceStyle` 默认就是 `auto`（不动括号、只重排缩进）。
- **与旧脚本配置冲突**：如果你以前运行过 `scripts/install-awa-code.ps1`，请从 `settings.json` 中删除 `files.associations` 里指向 `cpp` 的着色器扩展名关联，以及旧的 `awacode.languageServers` 中 id 为 `microshader` 的条目（否则 `*.shader` 会优先按用户配置落到 C++）。JS 入口在检测到 `*.shader -> cpp` 时也会给出清理指引（AwA 下引导打开设置手动删除）。
- **与 `zlorn.vstuc` 等 Unity 扩展并存时的语言归属**：AwA 对扩展名采用「先注册者先得」的规则，而热安装或升级扩展时，已经先启用的其他扩展会保留原注册位置，后启用的 MicroShader 排在后面。因此：
  - **冷启动（重开 AwA 窗口）后**：已启用并信任的语言按扩展 ID 字典序注册，本扩展先于 `zlorn.vstuc`，`.shader` 归属为 `shaderlab`，状态栏显示 **Unity ShaderLab**，使用我们自己的语法高亮。
  - **刚在已运行的窗口里安装/升级本扩展（尚未重开窗口）**：如果已装有 `zlorn.vstuc`，`.shader` 可能暂时被识别为 `UnityShader`（状态栏显示 `UNITYSHADER`），高亮暂时沿用 vstuc 的语法；**关闭并重新打开 AwA 窗口即恢复为 Unity ShaderLab 与我们的高亮**。不想重开窗口时，也可以点右下角语言模式手动切换为「Unity ShaderLab」。
  - 无论 `.shader` 归属为 `shaderlab` 还是 `UnityShader`，原生桥声明的语言列表都已包含两者，**原生 LSP（诊断、补全、跳转、大纲）都会启动**。实测过向 vstuc 的 `UnityShader` 语言二次绑定或注入我们的 grammar 在 AwA 0.1.25 中不会替换该语言已优先注册的 grammar，因此不注入冗余配置。
  - `.hlsl` / `.cginc` 归属：本扩展不声明这两个扩展名以避免在 VS Code 中抢占内置 `hlsl`（打包脚本对此有硬闸门）。在装有 vstuc 的 AwA 中，vstuc 会把它们注册为 `UnityShader`；在没有 vstuc 的 AwA 中它们默认识别为纯文本。由于原生 LSP 语言列表包含 `UnityShader` 和 `hlsl`，这两种常见情况下服务端仍能接管 LSP 功能（若 `.hlsl` 被识别为纯文本，则需先在语言模式里切换为 ShaderLab / UnityShader / hlsl 才会绑定）。
## 首次验证（30 秒）

1. **看状态栏** —— 打开任意 `.shader`，右下角应出现 `✓ MicroShader: 就绪`（仅 VS Code 及 JS 客户端模式）。
   在 AwA 原生桥托管模式下状态栏不显示此项，直接看第 2、3 步补全/跳转以及 Problems 诊断是否生效即可。
   若显示 `启动中` 卡住、`已停止` 或 `未就绪`，跳到下面的「故障排查」。
2. **试补全** —— 在一个已知类型的变量后敲 `.`，应弹出成员候选（如 URP 的 `Input` / `Surface` 结构体字段）。
3. **试跳转** —— 光标停在 `TransformObjectToHClip` 这类 URP 内建函数上按 `F12`，应跳到 `SpaceTransforms.hlsl`。
4. **试 `.compute`**（如果你有计算着色器）—— 打开任意 `.compute`，红线应指向真实 DXC 报错行；在 `#pragma kernel ` 之后应弹出本文件的 kernel 函数名。

任何一步不对，先执行命令 **`MicroShader: 复制诊断信息到剪贴板`**，把内容贴出来 ——
里面有扩展版本、实际使用的服务端路径、解析到的 Unity 工程根、客户端状态和最近 60 行日志。

## 设置

| 设置键 | 默认 | 说明 |
| :--- | :--- | :--- |
| `microshader.serverPath` | 空 | 自定义 `UnityShaderLsp.exe`（exe 或所在目录）。留空用扩展内置的二进制。 |
| `microshader.attachForeignLanguages` | `true` | 是否也接管由其它扩展注册语言的 shader 文件（如 Unity 官方扩展的 `UnityShader`）。关掉后只服务语言为 `shaderlab` 的文件。 |
| `microshader.analysisDebounceMs` | 空 | 打字防抖毫秒数。留空用服务端默认（300，夹取到 200–5000）。调大能削掉打字时的 CPU 峰值，代价是诊断更迟。 |
| `microshader.maxCompileThreads` | 空 | DXC 并行编译线程上限。留空用默认（4）。每多一路约多占 6 MB 私有内存；低配机器调小可降内存/CPU 峰值。 |
| `microshader.syncIncludeFallbackFiles` | 空 | 补全一时没有现成结果时，最多同步去读几个「当前块直接 include 的文件」兜底。留空用默认（2）；`0` = 补全路径完全不读盘。 |
| `microshader.trace` | `off` | 把扩展与服务端之间的 LSP 报文写进 `MicroShader (LSP Trace)` 输出通道。`off` / `messages`（方法名与耗时）/ `verbose`（完整报文体）。 |
| `microshader.braceStyle` | `auto` | 保存（`Ctrl+S`）时的花括号风格。`auto` = 保持文件本来的风格，只重排缩进（**一个括号都不动**）；`allman` = 块开括号独占一行；`kr` = 块开括号跟在头部行末。只处理块开括号，初始化器（`= {`）与单行块不参与。 |

改完这些设置会弹一条「需要重启语言服务器」的提示，点「立即重启」即可生效。

## 常用命令

在命令面板（`Ctrl+Shift+P`）输入 `MicroShader`：

| 命令 | 用途 |
| :--- | :--- |
| `MicroShader: 重启语言服务器` | 改完设置、或状态异常时。点状态栏也能触发。 |
| `MicroShader: 打开日志` | 打开 `MicroShader` 输出通道。 |
| `MicroShader: 复制诊断信息到剪贴板` | 打包现场信息，求助时直接贴。 |
| `MicroShader: 诊断当前文件（语言/服务器状态）` | 一行问答：当前文件的 languageId、扩展激活没、客户端状态。 |

## 故障排查（按症状）

### 状态栏显示「MicroShader: 未就绪」

服务端二进制探测失败，扩展会同时弹一条带「打开设置」按钮的错误。

- **原因**：扩展内置的 `bin/UnityShaderLsp.exe` 或 `bin/dxcompiler.dll` 缺失；或 `microshader.serverPath` 指向了没有 exe 的位置。
- **确认**：执行「复制诊断信息」看「实际使用的服务端」那一行。
- **怎么办**：清空 `microshader.serverPath` 用回内置二进制；或重新安装扩展。

### 状态栏显示「MicroShader: 已停止」，反复重试

- **原因**：非 Windows 平台（扩展会直接报「当前平台暂不支持」），或 exe 被杀软拦截、被占用。
- **确认**：「打开日志」看有没有 `语言服务器停止（将自动重试）`。
- **怎么办**：把扩展目录加入杀软白名单；或执行「重启语言服务器」。

### 补全一条候选都不出

按顺序做这三件事：

1. **看状态栏**。不是 `就绪` 的话先按上一节处理。
2. **看 languageId**。执行「诊断当前文件」，如果 `languageId` 不是 `shaderlab` / `UnityShader` / `hlsl`，说明文件被别的扩展注册成了别的语言 —— 打开设置把 `microshader.attachForeignLanguages` 保持为 `true`。
3. **看「解析到的 Unity 工程根」**。执行「复制诊断信息」可以看到它。它只是启动时的默认值：
   每个文件实际用的是**它自己所在的那个工程**（从文件路径向上找工程标记）。所以「把装着多个 Unity 工程的父目录当工作区」
   或「只把一个 .shader 拖进窗口」这两种打开方式都能正常解析，不需要把工作区缩到单个工程目录。

### 补全响应慢怎么办

先记一个量级：**服务端自己在毫秒级就答完（实测每次 1~4 ms）**。如果你感受到的延迟是几百毫秒级，几乎一定出在客户端一侧，按下面的顺序排查：

1. **先排除其他扩展的行内补全。** 同时安装多个补全扩展时，各自的延迟会叠加。实测：某个 AI 补全扩展会给补全叠加约 800 ms 延迟，禁用它之后同一操作降到 93 ms。
2. **如果只是「窗口刚打开的前 20~30 秒慢，之后恢复正常」** —— 那是多个扩展在启动时互相争抢（激活争用），不是本扩展本身慢。用命令面板里的 `Developer: Start Extension Bisect` 二分定位，或用 `Profiles: Create Profile` 建一个只装本扩展的专用配置对比一次。
3. **以上都排除后，再用设置里的三个性能旋钮降低服务端 CPU 峰值**（代价是响应略迟，功能不变）：
   - `microshader.analysisDebounceMs` 调大 —— 打字时更少触发诊断；
   - `microshader.maxCompileThreads` 调小 —— 限制 DXC 并行编译线程数；
   - `microshader.syncIncludeFallbackFiles` 设为 `0` —— 补全路径完全不读盘。

   改完按提示重启语言服务器生效；默认值见上面的「设置」一节。

### 诊断只剩 MS0001（包路径未解析）

按下面顺序看：

1. **工程有没有 `Packages/` 与 `Library/PackageCache/`** —— 工程还没在 Unity 里被打开过一次时，包缓存目录是不存在的。
   把工程在 Unity 里打开一次（或让它完成包恢复）即可。
2. **这个包是不是真的没装** —— 工程没装 URP 却 `#include "Packages/com.unity.render-pipelines.universal/…"`，
   这时报「该包不在当前工程的包拓扑中」是如实报错，不是误报。
3. **版本是不是 0.1.16 之前** —— 那些版本在「工作区是装着多个 Unity 工程的父目录」打开时会整片误报，升级即可消失。

### 保存（`Ctrl+S`）时会改动我的括号 / 缩进

本扩展从 0.1.23 起自己提供保存格式化，默认 `microshader.braceStyle = auto`（**不动括号**，只重排缩进）。如果你遇到的是「保存后大括号被挪到签名行尾」这类改动，按下面顺序排查：

1. **先确认是不是本扩展干的**。执行「复制诊断信息到剪贴板」，看 `braceStyle 设置` 那一行；再临时把 `microshader.braceStyle` 设成 `auto` 并重启语言服务器，如果改动消失，就是本扩展的风格设置（改成 `allman` / `kr` 即为对应风格）。
2. **如果设成 `auto` 后仍然被改** —— 那是**另一个扩展**在保存时原地重写文件。已知的一个：`flone.shader-formatter`（它注册了 `onDidSaveTextDocument` 保存钩子并调用外部二进制重写文件，与「谁是默认格式化器」无关，所以改 `editor.defaultFormatter` 拦不住它）。
   - **怎么办**：`code --disable-extension flone.shader-formatter`（或按需在扩展面板里禁用）。
   - **怎么确认它真的停了**：`code --list-extensions` 列的是「已安装」而不是「已启用」，停用的扩展**仍会出现在列表里**，不能用它判断。

### `.shader` 文件没有语法高亮

- **原因**：文件关联被别的扩展抢走（典型是 Unity 官方扩展把 `.shader` 注册成 `UnityShader`）。
- **怎么办**：状态栏右下角点语言名 → 选 `Unity ShaderLab`；或在设置里给 `files.associations` 加 `"*.shader": "shaderlab"`。本扩展按**文件名模式**挂接语言服务器，所以高亮归属和补全是否生效是两件独立的事 —— 高亮没了不代表补全失效。

### 一打开就进 Restricted Mode，扩展不工作

VS Code 的[工作区信任](https://code.visualstudio.com/docs/editor/workspace-trust)机制。本扩展已声明支持不受信任的工作区（它只在本地读工程文件、不执行工作区代码），因此**不会**因此被禁用；如果你看到它被禁用，检查是不是企业策略强制了 `security.workspace.trust`。

## 可选：安装 Unity 编辑器桥接

装上它，诊断会用上 Unity 编辑器**实测**的全局宏与关键字状态（而不是从工程文件推断）。

把 `client/unity/MicroShaderBridge/` 整个文件夹复制到你工程的任意 `Editor` 目录下（例如 `Assets/Editor/MicroShaderBridge/`）即可。零依赖、不占网络端口（只绑 `127.0.0.1`）。

装与不装，**正常情况下的诊断结果应逐条相同** —— 桥接只是让宏状态更贴近编辑器实测。细节见 `client/unity/README.md`。

## 卸载与回滚

```powershell
code --uninstall-extension microshader.unity-shader-lsp
```

回滚到旧版本：直接用 `--install-extension` 装上旧版 vsix，加 `--force`。

---

完整的功能范围、性能口径与已知缺口见仓库根 `README.md`。

---

## 许可证与致谢

本扩展基于 MIT License 发布（见仓库根 `LICENSE`）。

语法高亮的 HLSL 部分规则基于 `microsoft/vscode` 内置的 HLSL TextMate grammar（MIT License，© Microsoft Corporation；该 grammar 原文件亦注明转换自 `tgjones/shaders-tmLanguage`）。
