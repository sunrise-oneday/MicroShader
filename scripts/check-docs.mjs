#!/usr/bin/env node
// 仓库文档与代理指令的机械检查。用法：node scripts/check-docs.mjs
// 退出码 0 表示全部通过；1 表示有违规项。纯文本检查，不依赖任何第三方包。

import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import process from 'node:process';

const root = process.cwd();
const failures = [];
const fail = (rule, file, message) => failures.push({ rule, file, message });

const tracked = execFileSync('git', ['-C', root, 'ls-files', '-z'], { encoding: 'utf8' })
  .split('\0')
  .filter(Boolean);

const mdFiles = tracked.filter((f) => f.endsWith('.md') || f.endsWith('.mdx'));
const csFiles = tracked.filter((f) => f.endsWith('.cs'));
const read = (f) => fs.readFileSync(path.join(root, f), 'utf8');

// Markdown 标题转 GitHub 锚点。保留中日韩文字，去掉标点，空格与连续连字符折叠。
const slug = (text) =>
  text
    .trim()
    .toLowerCase()
    .replace(/<[^>]*>/g, '')
    .replace(/[^\p{L}\p{N}\p{M}\s_-]/gu, '')
    .replace(/\s+/g, '-')
    .replace(/-+/g, '-')
    .replace(/^-|-$/g, '');

const anchorsByFile = new Map();
for (const file of mdFiles) {
  const seen = new Map();
  const anchors = new Set();
  for (const line of read(file).split(/\r?\n/)) {
    const m = /^#{1,6}\s+(.*)$/.exec(line);
    if (!m) continue;
    const base = slug(m[1]);
    const n = seen.get(base) ?? 0;
    seen.set(base, n + 1);
    anchors.add(n === 0 ? base : base + '-' + n);
  }
  anchorsByFile.set(file, anchors);
}

// 1. 相对链接与锚点必须存在。外部链接不联网校验。
const linkPattern = /!?\[([^\]]*)\]\(([^)\s]+)(?:\s+"[^"]*")?\)/g;
for (const file of mdFiles) {
  const text = read(file);
  const dir = path.dirname(file);
  for (const m of text.matchAll(linkPattern)) {
    const target = m[2].replace(/^<|>$/g, '');
    if (/^(https?:|mailto:|tel:|data:)/i.test(target) || target.startsWith('#')) continue;
    const [rel, anchor] = target.split('#');
    if (!rel) continue;
    const resolved = path.normalize(path.join(dir, decodeURIComponent(rel))).replace(/\\/g, '/');
    const abs = path.join(root, resolved);
    if (!fs.existsSync(abs)) {
      fail('link-target', file, '链接目标不存在：' + target);
      continue;
    }
    if (anchor && resolved.endsWith('.md') && anchorsByFile.has(resolved)) {
      const decoded = decodeURIComponent(anchor).toLowerCase();
      if (!anchorsByFile.get(resolved).has(decoded)) {
        fail('link-anchor', file, '锚点不存在：' + target);
      }
    }
  }
}

// 2. 反引号里的仓库路径必须存在。只认仓库根相对前缀，避免把代码片段当路径。
const rootPrefixes = ['src/', 'client/', 'docs/', 'scripts/', 'probes/', 'tests/', 'samples/', 'tools/', 'third_party/'];
// 打包脚本才会生成的目录，干净 checkout 里不存在，不能当作文档错误。
const generatedPrefixes = ['client/vscode/bin/'];
const rootFiles = new Set(tracked);
for (const file of mdFiles) {
  const text = read(file);
  for (const m of text.matchAll(/`([^`\n]+)`/g)) {
    let token = m[1].trim().replace(/[.,;:，。；：）)]+$/, '');
    if (!/^(src|client|docs|scripts|probes|tests|samples|tools|third_party)\//.test(token)) continue;
    if (/[<>*%\s|]|\.\.\./.test(token)) continue;
    if (generatedPrefixes.some((p) => (token + '/').startsWith(p))) continue;
    token = token.replace(/[\\/]$/, '');
    if (!fs.existsSync(path.join(root, token))) {
      fail('path-token', file, '反引号路径不存在：' + token);
    }
  }
}

// 3. C# 注释只写自然语言，不允许 MD / HTML 标记。
const markupPattern = /<\/?(?:c|para|list|item|b|i)\b|`/i;
for (const file of csFiles) {
  const lines = read(file).split(/\r?\n/);
  lines.forEach((line, index) => {
    const t = line.trimStart();
    if (!(t.startsWith('//') || t.startsWith('/*') || t.startsWith('*'))) return;
    if (markupPattern.test(line)) {
      fail('comment-markup', file, '注释含标记：第 ' + (index + 1) + ' 行：' + t.slice(0, 80));
    }
  });
}

// 4. 零第三方 NuGet：工程不得引用包，包源必须清空。
for (const file of tracked.filter((f) => f.endsWith('.csproj'))) {
  if (/<PackageReference\b/.test(read(file))) fail('nuget-package', file, '工程引用了第三方包');
}
if (tracked.includes('NuGet.config')) {
  const nuget = read('NuGet.config');
  if (!/<clear\s*\/>/.test(nuget)) fail('nuget-source', 'NuGet.config', '包源未清空（缺少 <clear />）');
  if (/<add\s+key=/i.test(nuget)) fail('nuget-source', 'NuGet.config', '包源里仍有 <add> 项');
}

// 5. 发布三入口必须保持等价。逐项检查所有入口都具备同一组关键行为。
const publishEntries = ['scripts/publish-aot.ps1', 'scripts/publish-aot.cmd', 'scripts/publish-aot.sh'];
const parityMarkers = [
  ['AOT 发布开关', /PublishAot=true/i],
  ['编译器 DLL', /dxcompiler\.dll/i],
  ['校验器 DLL', /dxil\.dll/i],
  ['调试符号归档', /symbols/i],
  ['真加载 DXC 的门禁', /--version/],
];
for (const entry of publishEntries) {
  if (!tracked.includes(entry)) {
    fail('publish-pair', entry, '入口缺失');
    continue;
  }
  const text = read(entry);
  for (const [label, re] of parityMarkers) {
    if (!re.test(text)) fail('publish-parity', entry, '缺少与其它入口等价的行为：' + label);
  }
}

// 5b. 文档里提到的 microshader.* 配置项必须真的存在于扩展清单。
const pkgFile = 'client/vscode/package.json';
if (tracked.includes(pkgFile)) {
  const pkg = JSON.parse(read(pkgFile));
  const known = new Set(Object.keys(pkg.contributes?.configuration?.properties ?? {}));
  for (const file of mdFiles) {
    for (const m of read(file).matchAll(/microshader\.[A-Za-z0-9]+(?![\w-])/g)) {
      if (!known.has(m[0])) fail('config-key', file, '配置项不存在于 package.json：' + m[0]);
    }
  }
}

// 6. 根指令文件设上限，防止再次膨胀成第二套文档。
const budget = new Map([['AGENTS.md', 8192], ['CLAUDE.md', 8192]]);
for (const [file, limit] of budget) {
  if (!tracked.includes(file)) continue;
  const size = fs.statSync(path.join(root, file)).size;
  if (size > limit) fail('instruction-budget', file, '根指令超过 ' + limit + ' 字节：' + size);
}

// 7. 仓库文档不写本机绝对路径（历史变更日志与明确标注的示例除外）。
const absoluteAllowlist = new Set(['client/vscode/CHANGELOG.md', 'samples/README.md', 'CLAUDE.md']);
for (const file of mdFiles) {
  if (absoluteAllowlist.has(file)) continue;
  read(file).split(/\r?\n/).forEach((line, index) => {
    // 盘符 + 单个斜杠/反斜杠；排除 https:// 之类 URL（盘符前有单词字符）与 // 后的 URI 片段。
    if (/(?<![A-Za-z0-9+.\/-])[A-Za-z]:[\\/](?![\\/])/.test(line)) {
      fail('absolute-path', file, '第 ' + (index + 1) + ' 行写了本机绝对路径：' + line.trim().slice(0, 80));
    }
  });
}

// 8. 没有孤儿文档：每份文档都应能从 README / ARCHITECTURE / CONTRIBUTING 链到。
const entrypoints = ['README.md', 'ARCHITECTURE.md', 'CONTRIBUTING.md'].filter((f) => tracked.includes(f));
const reachable = new Set(entrypoints);
const queue = [...entrypoints];
while (queue.length > 0) {
  const file = queue.shift();
  for (const m of read(file).matchAll(linkPattern)) {
    const target = m[2].split('#')[0];
    if (!target || /^(https?:|mailto:|tel:|data:)/i.test(target)) continue;
    const resolved = path.normalize(path.join(path.dirname(file), decodeURIComponent(target))).replace(/\\/g, '/');
    if (resolved.endsWith('.md') && tracked.includes(resolved) && !reachable.has(resolved)) {
      reachable.add(resolved);
      queue.push(resolved);
    }
  }
}
const orphanAllowlist = new Set(['client/vscode/CHANGELOG.md', 'client/vscode/media/walkthrough-1-open.md', 'client/vscode/media/walkthrough-2-completion.md', 'client/vscode/media/walkthrough-3-bridge.md', 'CLAUDE.md', 'AGENTS.md']);
for (const file of mdFiles) {
  if (!reachable.has(file) && !orphanAllowlist.has(file)) {
    fail('orphan-doc', file, '没有从 README / ARCHITECTURE / CONTRIBUTING 链入');
  }
}

if (failures.length === 0) {
  console.log('check-docs: 通过（' + mdFiles.length + ' 份 Markdown，' + csFiles.length + ' 个 C# 文件）');
  process.exit(0);
}
for (const f of failures) console.log(f.rule.padEnd(18) + ' ' + f.file + ' :: ' + f.message);
console.log('\ncheck-docs: ' + failures.length + ' 项违规');
process.exit(1);
