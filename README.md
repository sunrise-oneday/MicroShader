# MicroShader

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

Unity ShaderLab / HLSL / Compute 的语言服务器——在 VS Code 或 Sublime Text 里写 shader 时实时给出 DXC 编译诊断、成员补全和定义跳转。

## 功能

- **即时诊断** — 打字停顿 300ms 触发当前 Pass 的诊断；`Ctrl+S` 触发全文件全量诊断，无需切回 Unity 看 Console
- **保存时格式化** — `Ctrl+S` 重排缩进，**默认不动括号风格**（你的 Allman 还是 K&R 原样保留）；`HLSLINCLUDE` / `HLSLPROGRAM` / `CGPROGRAM` 块内代码按块标记缩进一级，块内 `#include` / `#pragma` 与 `#if` / `#else` / `#endif` 一同对齐；想统一风格就设 `microshader.braceStyle` 为 `allman` 或 `kr`
- **Compute 支持** — `.compute` 文件按 kernel 产出 cs_6_0 编译单元，compute 专有符号与 `#pragma` 入口函数补全
- **URP 路径穿透** — 直接理解 `#include "Packages/com.unity.render-pipelines.universal/..."` 与 core 等渲染管线包，覆盖 5 类包来源；兼容 Unity 2022 与 Unity 6（`Editor/Data/Resources/CGIncludes`）的内置头文件目录
- **精确错误归属** — 注入 `#line` 锚定，外部头文件的错误重映射回本文件的 `#include` 行；`Varyings` 未定义降级为带修复说明的警告，`#pragma vertex` / `#pragma kernel` 入口函数缺失给出明确错误
- **智能补全** — 结构体成员 / 内建向量分量 / 嵌套成员链 / 文档内符号 / 本文件与 include 链的函数 / 宏定义 / URP 函数 / 括号实参 / 纹理派生 / 内建类型 / ShaderLab 标签值 / **ShaderLab 渲染状态命令与值**（`ZTest Always`、`ZWrite Off`、`Cull Off`、`Blend` 因子、模板 `Comp / Pass / Fail` 等，带中文说明）/ **HLSL 属性标注**（敲 `[` 补出 `[branch]` / `[flatten]` / `[loop]` / `[unroll]` / `[numthreads]` 等）
- **F12 跳转** — 定义穿透 + `#include` 超链接，光标在 include 路径上按 F12 直接打开目标头文件（引号 / 尖括号 / `#include_with_pragmas` / 各管线包通用）+ 文档大纲
- **折叠范围** — 按 SubShader / Pass / HLSLPROGRAM 结构 + 收尾注释配对折叠，VS Code 粘滞滚动自动识别
- **头文件修改自动刷新** — 改好 `.hlsl` / `.cginc` 后保存，引用它的 `.shader` 红线自动消失
- **Unity 桥接稳定** — 例行重写不触发重连，读循环不卡死，读故障后自动重连，Console 不再反复刷「客户端接入」
- **包拓扑热更新** — 装包或改 manifest 后不需要重启编辑器，按文件所属工程解析包依赖
- **平台能力宏感知** — 平台宏跟随桥接上报的图形 API，不再恒按 D3D11
- **极低占用** — Native AOT 原生 exe ~4 MB，常驻内存 ≤ 30 MB，冷启动 ≤ 30 ms
- **零第三方依赖** — 构建可完全离线，DXC 走自研 COM vtable 垫片

## 架构

```text
┌─────────────────────────────────────────────────────┐
│    前端 (VS Code .vsix / Sublime Text LSP plugin)    │
└──────────────────────────▲──────────────────────────┘
                           │ LSP 3.17 over Stdio
┌──────────────────────────▼──────────────────────────┐
│         UnityShaderLsp.exe (.NET 10 Native AOT)      │
│                                                      │
│  切片 → VFS 路径解析 → 装配锚定 → DXC 编译 → 诊断归属  │
└──────────────────────────┬──────────────────────────┘
                           │ 进程内 P/Invoke
┌──────────────────────────▼──────────────────────────┐
│              dxcompiler.dll (DXC SM6.0)               │
└─────────────────────────────────────────────────────┘
```

## 快速开始

### 构建

需要 .NET SDK 10（见 `global.json`）和 Node.js（扩展打包用）。

```bash
git clone https://github.com/sunrise-oneday/MicroShader.git
cd MicroShader
dotnet build MicroShader.sln -c Release
```

### 自检

```powershell
$env:MICROSHADER_UNITY_PROJECT = '<你的 Unity 工程根>'
.\src\MicroShader.SelfTest\bin\Release\net10.0\MicroShader.SelfTest.exe --selftest --urp '<URP 包目录>'
```

### VS Code 扩展

```powershell
pwsh -File scripts\publish-aot.ps1
pwsh -File scripts\package-vsix.ps1 -Install
```

装完后 `Ctrl+Shift+P` → `Developer: Reload Window`。

支持文件类型：`.shader` / `.cginc` / `.hlsl` / `.glslinc` / `.shaderinc` / `.compute`

### Sublime Text

下载 Release 里的 `LSP-MicroShader.sublime-package`，放到 Sublime 的 `Packages/` 目录。需要 [LSP](https://packagecontrol.io/packages/LSP) 包。详见 [`client/sublime/README.md`](client/sublime/README.md)。

## 文档

| 文档 | 内容 |
|---|---|
| [ARCHITECTURE.md](ARCHITECTURE.md) | 架构总览、模块速查 |
| [CONTRIBUTING.md](CONTRIBUTING.md) | 贡献指南 |
| [docs/module-contracts.md](docs/module-contracts.md) | 功能模块说明书（功能 / 保证 / 限制 / 代码入口） |
| [docs/testing-guidelines.md](docs/testing-guidelines.md) | 测量类结论的准入规则 |
| [samples/](samples/) | 示例 shader 与用法 |
| [client/vscode/README.md](client/vscode/README.md) | 安装与排障 |
| [client/sublime/README.md](client/sublime/README.md) | Sublime Text 接入 |
| [client/unity/README.md](client/unity/README.md) | Unity 桥接安装与排障 |

## 技术栈

.NET 10 Native AOT · DXC SM6.0 · LSP 3.17 · Windows x64

## License

[MIT](LICENSE)
