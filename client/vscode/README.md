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

AwA Code 可以直接安装本扩展的 `.vsix`，但它的扩展桥只把部分语言功能接进编辑器（签名帮助、文档符号、折叠范围等在 VSIX 桥里只登记为 `other`），而且内置语言表不含 `.shader`。
所以 AwA 下采用「原生 LSP + 伴生扩展」两层配合：

- **原生 LSP 负责语言能力**：AwA 按 `awacode.languageServers` 配置直接启动并托管 `UnityShaderLsp.exe`。诊断、补全（含 include 链符号）、参数提示、`F12` 跳定义、大纲与面包屑、重排缩进都走这条通道。
- **伴生扩展负责外围入口**：扩展代码检测到宿主是 AwA（`vscode.env.appName` 以 `AwA.Code` 开头）后，只保留状态栏、MicroShader 诊断/日志/复制诊断命令和原生 LSP 配置自检，不再启动自己的 `LanguageClient`，因此不会重复拉起第二个服务端进程。

### 安装步骤

前置条件：AwA Code 已启动过一次（profile 目录已生成），并且是 Windows x64。

1. 在扩展面板右上角「更多操作...」→「从 VSIX 安装...」，选中 `dist/` 下的 `.vsix`。
   AwA 的 `awacode` 命令行没有 `--install-extension` 参数，这一步在界面里完成。
2. 装完在扩展卡片上点「信任并启用」，并在弹出的摘要确认框里确认。第三方代码必须显式信任后才会运行。
3. 在仓库根目录运行配置脚本，授权你的 Unity 工程目录（填上层公共目录也可以，能授权它下面的所有工作区）：

   ```powershell
   # 默认写到 %LOCALAPPDATA%\AwA.Code\profile\settings.json
   pwsh -File scripts/install-awa-code.ps1 -UnityProject '你的 Unity 工程目录'

   # 如果 AwA 是用 --user-data-dir 启动的，把同一个目录传给 -ProfileDir
   pwsh -File scripts/install-awa-code.ps1 -ProfileDir '你的 profile 目录' -UnityProject '工程 A','工程 B'
   ```

   脚本会自动找到已安装 VSIX 内的 `UnityShaderLsp.exe`（找不到才回退仓库 `client/vscode/bin`），合并写入 `files.associations` 和 `awacode.languageServers`，并在同目录留一份带时间戳的 `.bak` 备份。
4. 完全退出并重开 AwA Code，且确保打开的文件夹已授予信任（启动时加 `--trust-workspace` 或在界面弹窗里确认）。工作区未信任时，AwA 不会启动原生语言服务器。

### 命令行 `-g` 的使用边界

`awacode --user-data-dir <目录> -g <文件>:<行>:<列>` 的跳转定位只在冷启动新窗口时生效；窗口已经开着时再调用 `-g`，只会把文件打开，不会跳到指定行列。已在编辑器里时，用内置的「转到行」功能定位。

### AwA 下的设置与限制

- **参数来源不同**：服务端由 AwA 拉起，命令行参数取 `awacode.languageServers` 里的 `args`。脚本会自动把 `settings.json` 里已有的扁平键（`microshader.braceStyle`、`microshader.analysisDebounceMs`、`microshader.maxCompileThreads`、`microshader.syncIncludeFallbackFiles`）翻译成对应参数。之后改了这些值，重跑一遍脚本或手动改 `args`，再重启语言服务器。
- **重启语言服务器**：点状态栏或执行 `MicroShader: 重启语言服务器` 时，扩展会先尝试调内置重启命令；当前 AwA 扩展桥的命令白名单不放行这个调用，会提示你到命令面板手动执行内置的「语言服务器: 重启语言服务器」（该内置命令已实测会重启服务端进程）。
- **文件关联不要在工作区里被改回**：`.shader`、`.compute`、`.glslinc`、`.shaderinc`、`.hlsl`、`.cginc`、`.hlsli` 统一关联为 `cpp`，状态栏语言模式会显示 `C++`。这样做是因为 AwA 编辑器只内置了 C++、C# 等 21 种 Monarch 分词器，没有 ShaderLab / HLSL；借用 C++ 语法器才能让关键字、预处理指令、字符串、注释、数字上色。原生 LSP 的语言列表也因此只声明 `cpp`，服务端会按扩展名忽略真正的 `.cpp` 等非着色器文档，不影响普通 C++ 文件。如果工作区的 `.vscode/settings.json` 覆盖了 `files.associations`（把 `*.shader` 指回 `plaintext` 或 `shaderlab`），高亮会消失或原生服务端收不到该语言。
- **语法高亮与超链接**：AwA 用自带的 `cpp` 分词器给着色器上色，效果接近 VS Code 的 C/C++ 高亮：`float`、`return`、`struct` 等关键字、`#include` / `#pragma` 等预处理指令、字符串、注释、数字、属性名都会着色；`Shader`、`SubShader`、`float4`、`float3` 这类非 C++ 关键字会按普通标识符颜色显示，与 VS Code 的完整 ShaderLab TextMate 高亮不完全相同。`#include` 可点超链接与 LSP 折叠范围请求在 AwA 原生 LSP 通道未接入（代码块折叠可用 AwA 本地折叠）。这不影响诊断、补全、参数提示与跳转。
- **升级扩展后重跑一次脚本**：原生 LSP 的 `command` 指向具体版本的包内目录（路径里带版本号和包哈希）。升级 VSIX 后重跑一次 `install-awa-code.ps1`，它就会切到新版本的内置二进制。
- **自检**：执行 `MicroShader: 诊断当前文件（语言/服务器状态）`，弹出的信息里 `clientState` 应显示 `awa-native-lsp`，同时任务管理器里应只有一个由 AwA 拉起的 `UnityShaderLsp.exe`。

## 首次验证（30 秒）

1. **看状态栏** —— 打开任意 `.shader`，右下角应出现 `✓ MicroShader: 就绪`。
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
