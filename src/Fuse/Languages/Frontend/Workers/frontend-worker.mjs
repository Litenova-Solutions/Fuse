// Warm TypeScript and Svelte check worker (frontend-worker.mjs).
//
// One persistent Node process speaking line-delimited JSON over stdio:
//   request  {"id":1,"method":"check","params":{...}}
//   response {"id":1,"ok":true,"result":{...}}
//   response {"id":1,"ok":false,"error":{"code":"...","message":"..."}}
//
// Methods: initShard, setOverlays, check, outline, refs, scan,
// mergeThreeWay, dropShard, ping, stats.
//
// The worker loads the consumer project's own `typescript`, `svelte`, and
// `svelte2tsx` packages from node_modules. It hosts one classic
// ts.createLanguageService per leaf tsconfig shard over a shared
// DocumentRegistry, transforms .svelte components with svelte2tsx, runs
// svelte.compile for template, rune, CSS, and accessibility diagnostics, and
// transforms .svelte.ts rune modules with svelte/compiler compileModule
// before TypeScript. When the consumer packages are missing, the worker
// still answers scan, outline, refs, and mergeThreeWay from ts-ast-scanner
// text analysis and reports syntax-level diagnostics with an honest
// prerequisite advisory instead of failing the RPC.

import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import * as fs from "node:fs";
import * as path from "node:path";
import * as readline from "node:readline";
import { createRequire } from "node:module";
import { pathToFileURL } from "node:url";
import {
  countLines,
  expandLeafTsconfigs,
  extractSvelteScripts,
  isSvelteFile,
  isSvelteModuleFile,
  mergeThreeWay as scannerMergeThreeWay,
  parseJsonc,
  readRawCompilerOptions,
  scanSource,
  semanticVerify,
  splitLines,
  stripCommentsAndStrings,
  toForwardSlash,
} from "./ts-ast-scanner.mjs";

export { expandLeafTsconfigs, scanSource, semanticVerify };

const FRONTEND_EXTENSIONS = new Set([".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte"]);
const MAX_FILES_PER_REQUEST = 2000;
const MAX_WALK_FILES = 500;
const MAX_BASELINE_BYTES = 2 * 1024 * 1024;
const RUNE_PRELUDE_LINES = [
  "declare function $state<T>(initial: T): T;",
  "declare function $derived<T>(value: T): T;",
  "declare function $effect(fn: () => void | (() => void)): void;",
  "declare function $props(): Record<string, unknown>;",
  "declare function $bindable<T>(initial?: T): T;",
  "declare function $inspect(...values: unknown[]): void;",
  "declare const $host: unknown;",
];

function nodeMajor() {
  const match = /^v?(\d+)/.exec(process.version ?? "");
  return match ? Number(match[1]) : 0;
}

function hashText(text) {
  return createHash("sha256").update(String(text ?? ""), "utf8").digest("hex").slice(0, 16);
}

function canonical(file) {
  const resolved = path.resolve(String(file));
  try {
    return fs.existsSync(resolved) ? fs.realpathSync(resolved) : resolved;
  } catch {
    return resolved;
  }
}

function isFile(file) {
  try { return fs.statSync(file).isFile(); } catch { return false; }
}

function isDirectory(file) {
  try { return fs.statSync(file).isDirectory(); } catch { return false; }
}

function readText(file) {
  return fs.readFileSync(file, "utf8");
}

function relTo(root, file) {
  const relative = path.relative(root, file);
  if (relative.startsWith("..") || path.isAbsolute(relative)) return toForwardSlash(file);
  return toForwardSlash(relative);
}

// ---------------------------------------------------------------------------
// Consumer package loading
// ---------------------------------------------------------------------------

function findInNodeModules(startDirs, packageName) {
  for (const start of startDirs) {
    if (!start) continue;
    let dir = path.resolve(start);
    for (let guard = 0; guard < 40; guard++) {
      const candidate = path.join(dir, "node_modules", packageName, "package.json");
      if (isFile(candidate)) {
        let version = null;
        try { version = parseJsonc(readText(candidate)).version ?? null; } catch { /* ignore */ }
        return { packageDir: path.dirname(candidate), version };
      }
      const parent = path.dirname(dir);
      if (parent === dir) break;
      dir = parent;
    }
  }
  return null;
}

function loadEntry(found, subpath) {
  if (!found) return null;
  const requireFromPkg = createRequire(path.join(found.packageDir, "package.json"));
  try {
    if (!subpath || subpath === "." || subpath === found.packageName) {
      return requireFromPkg(found.packageDir);
    }
    return requireFromPkg(path.join(found.packageDir, subpath));
  } catch {
    return null;
  }
}

async function importEntry(found, subpath) {
  if (!found) return null;
  try {
    const pkg = parseJsonc(readText(path.join(found.packageDir, "package.json")));
    const key = !subpath || subpath === "." ? "." : subpath.startsWith(".") ? subpath : `./${subpath}`;
    let entry = pkg.exports?.[key];
    if (entry === undefined && key === ".") entry = pkg.exports?.["."] ?? pkg.module ?? pkg.main ?? "index.js";
    if (typeof entry === "object" && entry !== null) entry = entry.import ?? entry.default ?? entry.require ?? entry.types ?? "index.js";
    if (typeof entry !== "string") return null;
    entry = entry.replace(/^\.\//, "");
    const loaded = await import(pathToFileURL(path.join(found.packageDir, entry)).href);
    return loaded?.default !== undefined && Object.keys(loaded).length <= 2 ? loaded : loaded;
  } catch {
    return null;
  }
}

const packageCache = new Map();

async function loadConsumerPackages(projectRoot, repoRoot) {
  const key = canonical(projectRoot || repoRoot || process.cwd());
  if (packageCache.has(key)) return packageCache.get(key);
  const starts = [projectRoot, repoRoot];
  const tsFound = findInNodeModules(starts, "typescript");
  const svelteFound = findInNodeModules(starts, "svelte");
  const svelte2tsxFound = findInNodeModules(starts, "svelte2tsx");
  const tsRaw = tsFound ? loadEntry(tsFound, ".") ?? await importEntry(tsFound, ".") : null;
  const ts = tsRaw?.createLanguageService ? tsRaw : tsRaw?.default?.createLanguageService ? tsRaw.default : null;
  const svelteCompiler = svelteFound ? await importEntry(svelteFound, "./compiler") ?? await importEntry(svelteFound, ".") : null;
  const svelte2tsxRaw = svelte2tsxFound ? await importEntry(svelte2tsxFound, ".") : null;
  const svelte2tsx = [svelte2tsxRaw?.svelte2tsx, svelte2tsxRaw?.default?.svelte2tsx, svelte2tsxRaw?.default, svelte2tsxRaw]
    .find((candidate) => typeof candidate === "function") ?? null;
  const result = {
    ts: ts && typeof ts.createLanguageService === "function" ? ts : null,
    tsVersion: tsFound?.version ?? null,
    svelteCompiler,
    svelteVersion: svelteFound?.version ?? null,
    svelte2tsx: typeof svelte2tsx === "function" ? svelte2tsx : null,
    svelte2tsxVersion: svelte2tsxFound?.version ?? null,
    found: { typescript: tsFound, svelte: svelteFound, svelte2tsx: svelte2tsxFound },
  };
  packageCache.set(key, result);
  return result;
}

function prerequisiteAdvisory(pkgs, needsSvelte) {
  const parts = [];
  if (nodeMajor() < 20) parts.push(`Node.js ${nodeMajor()} is older than Node.js 20; install Node.js 20+ to enable frontend checks`);
  if (!pkgs.ts) {
    if (!pkgs.found.typescript) parts.push("the 'typescript' package was not found in node_modules; run your package manager install (for example npm install) before frontend checks");
    else parts.push("the 'typescript' package in node_modules is incompatible and could not be loaded; reinstall dependencies before frontend checks");
  }
  if (needsSvelte && !pkgs.svelteCompiler) {
    if (!pkgs.found.svelte) parts.push("the 'svelte' package was not found in node_modules; run your package manager install before frontend checks");
    else parts.push("the 'svelte' package in node_modules is incompatible and could not be loaded; reinstall dependencies before frontend checks");
  }
  if (needsSvelte && !pkgs.svelte2tsx) {
    if (!pkgs.found.svelte2tsx) parts.push("the 'svelte2tsx' package was not found in node_modules; run your package manager install before frontend checks");
    else parts.push("the 'svelte2tsx' package in node_modules is incompatible and could not be loaded; reinstall dependencies before frontend checks");
  }
  return parts.length ? parts.join("; ") : null;
}

// ---------------------------------------------------------------------------
// Minimal source-map decoding (VLQ), enough for svelte2tsx and compileModule
// ---------------------------------------------------------------------------

const BASE64 = new Map([..."ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"].map((c, i) => [c, i]));

function decodeVlq(text, state) {
  let result = 0;
  let shift = 0;
  let digit = 0;
  do {
    const ch = text[state.index++];
    digit = BASE64.get(ch) ?? 0;
    result |= (digit & 31) << shift;
    shift += 5;
  } while (digit & 32);
  const negative = result & 1;
  result >>= 1;
  return negative ? -result : result;
}

export function decodeSourceMap(map) {
  const lines = [];
  if (!map || typeof map.mappings !== "string") return lines;
  let sourceIndex = 0;
  let sourceLine = 0;
  let sourceColumn = 0;
  let nameIndex = 0;
  for (const lineText of map.mappings.split(";")) {
    const segments = [];
    let generatedColumn = 0;
    if (lineText.length > 0) {
      for (const segmentText of lineText.split(",")) {
        if (segmentText.length === 0) continue;
        const state = { index: 0 };
        generatedColumn += decodeVlq(segmentText, state);
        if (state.index >= segmentText.length) continue;
        sourceIndex += decodeVlq(segmentText, state);
        sourceLine += decodeVlq(segmentText, state);
        sourceColumn += decodeVlq(segmentText, state);
        if (state.index < segmentText.length) nameIndex += decodeVlq(segmentText, state);
        segments.push({ generatedColumn, sourceIndex, sourceLine, sourceColumn });
      }
    }
    segments.sort((a, b) => a.generatedColumn - b.generatedColumn);
    lines.push(segments);
  }
  return lines;
}

export function mapGeneratedPosition(decoded, line, column) {
  if (!decoded || line < 1) return { line, column };
  const segments = decoded[line - 1];
  if (!segments || segments.length === 0) return { line, column };
  let best = null;
  for (const segment of segments) {
    if (segment.sourceIndex !== 0) continue;
    if (segment.generatedColumn <= column - 1) best = segment;
    else break;
  }
  if (!best) return { line, column };
  return { line: best.sourceLine + 1, column: best.sourceColumn + 1 };
}

function lineStartsOf(text) {
  const starts = [0];
  for (let i = 0; i < text.length; i++) {
    if (text[i] === "\n") starts.push(i + 1);
    else if (text[i] === "\r" && text[i + 1] !== "\n") starts.push(i + 1);
  }
  return starts;
}

function positionAtOffset(starts, offset) {
  let low = 0;
  let high = starts.length - 1;
  while (low <= high) {
    const mid = (low + high) >> 1;
    if (starts[mid] <= offset) low = mid + 1;
    else high = mid - 1;
  }
  const line = Math.max(0, high);
  return { line: line + 1, column: offset - starts[line] + 1 };
}

// ---------------------------------------------------------------------------
// Transforms: svelte2tsx for components, compileModule for rune modules
// ---------------------------------------------------------------------------

function transformSvelte(pkgs, filePath, text) {
  const fn = pkgs.svelte2tsx;
  if (typeof fn !== "function") return null;
  try {
    const result = fn(text, { filename: path.basename(filePath), isTsFile: false, strictMode: false });
    // svelte2tsx 0.7 returns { code: string, map, ... }; older versions
    // return a MagicString with toString() and generateMap().
    let code = "";
    if (typeof result === "string") code = result;
    else if (typeof result?.code === "string") code = result.code;
    else if (typeof result?.code?.toString === "function") code = result.code.toString();
    else if (typeof result?.toString === "function") code = result.toString();
    let map = result?.map ?? null;
    if (map && typeof map.generateMap === "function") {
      try { map = map.generateMap({ hires: true }); } catch { map = null; }
    }
    if (!map && typeof result?.generateMap === "function") {
      try { map = result.generateMap({ hires: true }); } catch { map = null; }
    }
    if (map && typeof map === "object" && typeof map.mappings !== "string" && typeof map.toString === "function") {
      try { map = JSON.parse(map.toString()); } catch { map = null; }
    }
    return { code, decoded: map ? decodeSourceMap(map) : null };
  } catch {
    return null;
  }
}

function transpileTypesOnly(pkgs, text) {
  const ts = pkgs.ts;
  if (!ts || typeof ts.transpileModule !== "function") return text;
  try {
    return ts.transpileModule(text, {
      compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ESNext },
      fileName: "module.ts",
    }).outputText;
  } catch {
    return text;
  }
}

function svelteCompileDiagnostics(pkgs, filePath, text) {
  const diagnostics = [];
  let fatal = false;
  const compile = pkgs.svelteCompiler?.compile;
  const compileModule = pkgs.svelteCompiler?.compileModule;
  const starts = lineStartsOf(text);
  const relative = path.basename(filePath);
  const pushWarning = (warning) => {
    const start = warning?.start ?? {};
    let line = Number(start.line ?? 1);
    let column = Number(start.character ?? start.column ?? 0) + 1;
    if (!Number.isFinite(line) || line < 1) {
      const pos = positionAtOffset(starts, Number(start.offset ?? 0));
      line = pos.line;
      column = pos.column;
    }
    diagnostics.push({
      path: filePath,
      line: Math.max(1, line),
      column: Math.max(1, column),
      id: String(warning?.code ?? "svelte-warning"),
      message: String(warning?.message ?? "svelte warning").split("\n")[0],
      relatedLocations: [],
    });
  };
  const pushThrown = (error) => {
    fatal = true;
    let line = 1;
    let column = 1;
    const position = error?.position;
    if (Array.isArray(position) && typeof position[0] === "number") {
      const pos = positionAtOffset(starts, position[0]);
      line = pos.line;
      column = pos.column;
    } else if (typeof error?.start?.offset === "number") {
      const pos = positionAtOffset(starts, error.start.offset);
      line = pos.line;
      column = pos.column;
    }
    diagnostics.push({
      path: filePath,
      line,
      column,
      id: String(error?.code ?? "svelte-compile-error"),
      message: String(error?.message ?? "svelte compile error").split("\n")[0],
      relatedLocations: [],
    });
  };
  if (isSvelteModuleFile(filePath)) {
    if (typeof compileModule === "function") {
      try {
        // compileModule parses JavaScript, so strip types with the consumer
        // typescript transpiler first. Precise type diagnostics still come
        // from the language-service pass over the original text.
        const out = compileModule(transpileTypesOnly(pkgs, text), { filename: relative });
        for (const warning of out?.warnings ?? []) pushWarning(warning);
      } catch (error) {
        pushThrown(error);
      }
    }
  } else if (isSvelteFile(filePath) && typeof compile === "function") {
    try {
      let source = text;
      const scripts = extractSvelteScripts(text);
      const tsScripts = scripts.filter((script) => /lang\s*=\s*["'](ts|typescript)["']/.test(script.attrs));
      if (tsScripts.length > 0 && pkgs.ts) {
        for (const script of [...tsScripts].sort((a, b) => b.start - a.start)) {
          source = source.slice(0, script.start) + transpileTypesOnly(pkgs, script.content) + source.slice(script.end);
        }
      }
      const out = compile(source, { filename: relative, generate: "client" });
      for (const warning of out?.warnings ?? []) pushWarning(warning);
    } catch (error) {
      pushThrown(error);
    }
  }
  return { diagnostics, fatal };
}

// ---------------------------------------------------------------------------
// Shards: one per leaf tsconfig, shared DocumentRegistry, overlay state
// ---------------------------------------------------------------------------

function defaultCompilerOptions(ts) {
  if (!ts) return { allowJs: false, checkJs: false };
  return {
    target: ts.ScriptTarget.ES2022,
    module: ts.ModuleKind.ESNext,
    moduleResolution: ts.ModuleResolutionKind.Bundler,
    strict: false,
    noEmit: true,
    skipLibCheck: true,
    esModuleInterop: true,
    allowImportingTsExtensions: true,
    allowNonTsExtensions: true,
    forceConsistentCasingInFileNames: false,
  };
}

function loadLeafOptions(ts, leafPath, projectRoot) {
  const warnings = [];
  if (!ts || !leafPath || !isFile(leafPath)) {
    if (leafPath && isFile(leafPath)) {
      const raw = readRawCompilerOptions(leafPath);
      warnings.push(...raw.warnings);
      return { options: { ...defaultCompilerOptions(null), ...raw.options }, warnings, fileNames: [] };
    }
    return { options: defaultCompilerOptions(ts), warnings, fileNames: [] };
  }
  try {
    const rawText = readText(leafPath);
    const rawJson = parseJsonc(rawText);
    if (Array.isArray(rawJson.compilerOptions?.plugins) && rawJson.compilerOptions.plugins.length > 0) {
      warnings.push(`stripped untrusted tsconfig plugins from ${toForwardSlash(leafPath)}`);
    }
    const parsed = ts.parseJsonConfigFileContent(rawJson, ts.sys, path.dirname(leafPath), undefined, leafPath);
    const options = { ...defaultCompilerOptions(ts), ...(parsed.options ?? {}) };
    delete options.plugins;
    options.noEmit = true;
    options.skipLibCheck = true;
    // Transformed .svelte snapshots keep their .svelte file name in the
    // program, which TypeScript only accepts with this option.
    options.allowNonTsExtensions = true;
    for (const error of (parsed.errors ?? []).slice(0, 5)) {
      warnings.push(`tsconfig ${toForwardSlash(leafPath)}: ${ts.flattenDiagnosticMessageText(error.messageText, " ")}`);
    }
    // Untrusted plugin hosts are stripped above; project references are
    // expanded into leaf shards by expandLeafTsconfigs, not by the service.
    return { options, warnings, fileNames: (parsed.fileNames ?? []).map((f) => canonical(f)) };
  } catch (error) {
    warnings.push(`could not load tsconfig ${toForwardSlash(leafPath)}: ${String(error?.message ?? error)}`);
    return { options: defaultCompilerOptions(ts), warnings, fileNames: [] };
  }
}

function overlayTextFor(shard, mode, file) {
  const key = canonical(file);
  const map = mode === "baseline" ? shard.baselineOverlays : shard.overlays;
  if (map && map.has(key)) return map.get(key);
  return undefined;
}

function currentTextFor(shard, mode, file, pkgs) {
  const overlay = overlayTextFor(shard, mode, file);
  let text = overlay === undefined ? null : overlay;
  if (text === null && overlay !== undefined) return null;
  if (text === null) {
    try { text = readText(file); } catch { return null; }
  }
  return transformForTypeScript(pkgs, shard, file, text).text;
}

function transformForTypeScript(pkgs, shard, file, text) {
  if (isSvelteFile(file)) {
    const cacheKey = `${canonical(file)}|${hashText(text)}|svelte`;
    if (shard.transformCache.has(cacheKey)) return shard.transformCache.get(cacheKey);
    const transformed = transformSvelte(pkgs, file, text);
    const entry = transformed
      ? { text: transformed.code, decoded: transformed.decoded, preludeLines: 0 }
      : { text, decoded: null, preludeLines: 0 };
    shard.transformCache.set(cacheKey, entry);
    return entry;
  }
  if (isSvelteModuleFile(file)) {
    return { text: RUNE_PRELUDE_LINES.join("\n") + "\n" + text, decoded: null, preludeLines: RUNE_PRELUDE_LINES.length };
  }
  return { text, decoded: null, preludeLines: 0 };
}

function createShardState(pkgs, params) {
  const projectRoot = path.resolve(String(params.projectRoot ?? params.repoRoot ?? process.cwd()));
  const repoRoot = params.repoRoot ? path.resolve(String(params.repoRoot)) : projectRoot;
  const warnings = [];
  let leafPaths = [];
  let expansionErrors = [];
  const requested = [];
  if (Array.isArray(params.tsconfigPaths)) requested.push(...params.tsconfigPaths.filter((p) => typeof p === "string"));
  if (typeof params.tsconfigPath === "string") requested.push(params.tsconfigPath);
  if (requested.length > 0) {
    for (const configPath of requested) {
      const expanded = expandLeafTsconfigs(path.resolve(configPath));
      expansionErrors.push(...expanded.errors);
      for (const leaf of expanded.leaves) if (!leafPaths.includes(leaf)) leafPaths.push(leaf);
    }
  }
  if (leafPaths.length === 0) {
    const candidates = [
      path.join(projectRoot, "tsconfig.json"),
      path.join(repoRoot, "tsconfig.json"),
      path.join(projectRoot, "jsconfig.json"),
      path.join(repoRoot, "jsconfig.json"),
    ];
    const found = candidates.find((c) => isFile(c));
    if (found) {
      const expanded = expandLeafTsconfigs(found);
      expansionErrors.push(...expanded.errors);
      leafPaths = expanded.leaves.length ? expanded.leaves : [found];
    }
  }
  const optionsByLeaf = new Map();
  const fileNamesByLeaf = new Map();
  for (const leaf of leafPaths) {
    const loaded = loadLeafOptions(pkgs.ts, leaf, projectRoot);
    optionsByLeaf.set(leaf, loaded.options);
    fileNamesByLeaf.set(leaf, loaded.fileNames);
    warnings.push(...loaded.warnings);
  }
  const compilerOptionsHash = hashText(JSON.stringify(leafPaths.map((leaf) => optionsByLeaf.get(leaf) ?? {})));
  const baselineCommit = typeof params.baselineCommit === "string" ? params.baselineCommit : "";
  const shardKey = [projectRoot, leafPaths.join(","), compilerOptionsHash, pkgs.tsVersion ?? "none", pkgs.svelteVersion ?? "none", baselineCommit].join("|");
  return {
    shardKey,
    projectRoot,
    repoRoot,
    leafPaths,
    expansionErrors,
    optionsByLeaf,
    fileNamesByLeaf,
    compilerOptionsHash,
    registry: pkgs.ts ? pkgs.ts.createDocumentRegistry(process.platform !== "win32", projectRoot) : null,
    services: new Map(),
    overlays: new Map(),
    baselineOverlays: new Map(),
    versions: new Map(),
    diskStats: new Map(),
    transformCache: new Map(),
    extraFiles: new Set(),
    mode: "current",
    svelteKitSnapshot: null,
    pkgs,
    warnings,
  };
}

function leafForFile(shard, file) {
  const target = canonical(file);
  let best = null;
  let bestLength = -1;
  for (const leaf of shard.leafPaths) {
    const names = shard.fileNamesByLeaf.get(leaf) ?? [];
    if (names.includes(target)) return leaf;
    const dir = canonical(path.dirname(leaf));
    if (target === dir || target.startsWith(dir + path.sep)) {
      if (dir.length > bestLength) { best = leaf; bestLength = dir.length; }
    }
  }
  return best;
}

function optionsForFile(shard, file) {
  const leaf = leafForFile(shard, file);
  if (leaf) return { leaf, options: shard.optionsByLeaf.get(leaf) ?? defaultCompilerOptions(shard.pkgs.ts) };
  const first = shard.leafPaths[0];
  return { leaf: first ?? null, options: first ? shard.optionsByLeaf.get(first) : defaultCompilerOptions(shard.pkgs.ts) };
}

function plainJsKind(file) {
  const lower = String(file).toLowerCase();
  return lower.endsWith(".jsx") ? "jsx" : "js";
}

function isPlainJs(file) {
  return /\.(js|jsx|mjs|cjs)$/i.test(String(file)) && !isSvelteModuleFile(file);
}

function isTypeScriptFamily(file) {
  return /\.(ts|tsx|mts|cts)$/i.test(String(file)) && !isSvelteModuleFile(file);
}

function serviceForShardLeaf(shard, leaf) {
  const ts = shard.pkgs.ts;
  if (!ts) return null;
  if (shard.services.has(leaf)) return shard.services.get(leaf);
  const options = leaf ? shard.optionsByLeaf.get(leaf) ?? defaultCompilerOptions(ts) : defaultCompilerOptions(ts);
  const useCaseSensitive = process.platform !== "win32" && process.platform !== "darwin";
  const host = {
    getScriptFileNames: () => {
      const names = new Set(leaf ? shard.fileNamesByLeaf.get(leaf) ?? [] : []);
      for (const extra of shard.extraFiles) names.add(extra);
      for (const key of shard.overlays.keys()) names.add(key);
      for (const key of shard.baselineOverlays.keys()) if (shard.mode === "baseline") names.add(key);
      return [...names].filter((name) => {
        const overlay = overlayTextFor(shard, shard.mode, name);
        return overlay !== null;
      });
    },
    getScriptVersion: (file) => {
      const canon = canonical(file);
      const key = `${canon}|${shard.mode}`;
      if (!shard.versions.has(key)) {
        const text = currentTextFor(shard, shard.mode, file, shard.pkgs);
        shard.versions.set(key, text === null ? "missing" : hashText(text));
        if (shard.mode === "current" && overlayTextFor(shard, "current", file) === undefined) {
          shard.diskStats.set(canon, statSignature(file));
        }
      }
      return shard.versions.get(key);
    },
    getScriptSnapshot: (file) => {
      const text = currentTextFor(shard, shard.mode, file, shard.pkgs);
      if (text === null) return undefined;
      return ts.ScriptSnapshot.fromString(text);
    },
    getCurrentDirectory: () => shard.projectRoot,
    getProjectVersion: () => {
      const names = host.getScriptFileNames();
      const parts = [shard.mode, ...names].sort();
      return hashText(parts.join("|") + "|" + [...shard.versions.values()].join("|"));
    },
    getCompilationSettings: () => options,
    getDefaultLibFileName: (opts) => ts.getDefaultLibFilePath(opts),
    fileExists: (file) => {
      if (overlayTextFor(shard, shard.mode, file) !== undefined) return overlayTextFor(shard, shard.mode, file) !== null;
      return ts.sys.fileExists(file);
    },
    readFile: (file) => {
      const text = currentTextFor(shard, shard.mode, file, shard.pkgs);
      return text === null ? undefined : text;
    },
    readDirectory: (...args) => ts.sys.readDirectory(...args),
    directoryExists: (dir) => ts.sys.directoryExists(dir),
    getDirectories: (dir) => ts.sys.getDirectories(dir),
    useCaseSensitiveFileNames: () => useCaseSensitive,
    getScriptKind: (file) => {
      const lower = String(file).toLowerCase();
      if (lower.endsWith(".svelte") || lower.endsWith(".tsx") || lower.endsWith(".jsx")) return ts.ScriptKind.TSX;
      if (lower.endsWith(".js") || lower.endsWith(".mjs") || lower.endsWith(".cjs")) return ts.ScriptKind.JS;
      if (lower.endsWith(".json")) return ts.ScriptKind.JSON;
      return ts.ScriptKind.TS;
    },
  };
  const service = ts.createLanguageService(host, shard.registry);
  shard.services.set(leaf, service);
  return service;
}

function applyOverlays(shard, overlays, targetMap) {
  if (!overlays || typeof overlays !== "object") return;
  for (const [file, content] of Object.entries(overlays)) {
    const key = canonical(file);
    targetMap.set(key, typeof content === "string" ? content : null);
    shard.versions.delete(`${key}|current`);
    shard.versions.delete(`${key}|baseline`);
  }
  shard.transformCache.clear();
}

// ---------------------------------------------------------------------------
// Fallback diagnostics when the consumer typescript package is unavailable
// ---------------------------------------------------------------------------

function fallbackDiagnostics(shard, file, text, options, forSvelteScript = false) {
  const diagnostics = [];
  const displayPath = file;
  const push = (line, column, id, message) => diagnostics.push({ path: displayPath, line, column, id, message, relatedLocations: [] });
  const starts = lineStartsOf(text);

  if (isSvelteFile(file) && !forSvelteScript) {
    diagnostics.push(...svelteFallbackDiagnostics(file, text));
    for (const script of extractSvelteScripts(text)) {
      const base = positionAtOffset(starts, script.start);
      for (const d of fallbackDiagnostics(shard, file, script.content, options, true)) {
        diagnostics.push({
          ...d,
          line: d.line + base.line - 1,
          column: d.line === 1 ? d.column + base.column - 1 : d.column,
        });
      }
    }
    return dedupeDiagnostics(diagnostics);
  }

  if (isPlainJs(file)) {
    if (!options?.allowJs) return [];
    if (!options?.checkJs) {
      // Syntax-only below; semantic checks are skipped for unchecked JS.
    }
  }

  const stripped = stripCommentsAndStrings(text);
  let braces = 0, parens = 0, brackets = 0;
  let braceLine = 1, parenLine = 1, bracketLine = 1;
  for (let idx = 0; idx < stripped.length; idx++) {
    const c = stripped[idx];
    const lineNo = positionAtOffset(starts, idx).line;
    if (c === "{") { braces += 1; if (braces === 1) braceLine = lineNo; }
    else if (c === "}") braces -= 1;
    else if (c === "(") { parens += 1; if (parens === 1) parenLine = lineNo; }
    else if (c === ")") parens -= 1;
    else if (c === "[") { brackets += 1; if (brackets === 1) bracketLine = lineNo; }
    else if (c === "]") brackets -= 1;
    if (braces < 0 || parens < 0 || brackets < 0) {
      push(lineNo, 1, "syntax-error", "unbalanced delimiters");
      return diagnostics;
    }
  }
  if (braces > 0) push(braceLine, 1, "syntax-error", "missing closing brace");
  if (parens > 0) push(parenLine, 1, "syntax-error", "missing closing parenthesis");
  if (brackets > 0) push(bracketLine, 1, "syntax-error", "missing closing bracket");

  const checkJsSemantic = !isPlainJs(file) || options?.checkJs;
  if (checkJsSemantic) {
    const verify = semanticVerify(file, text, null);
    if (!verify.ok && verify.reason?.startsWith("duplicate-binding")) {
      const name = verify.reason.split(": ").pop();
      const matchIndex = stripped.search(new RegExp(`\\b(?:const|let|var|function|class)\\s+${name}\\b`));
      const pos = matchIndex >= 0 ? positionAtOffset(starts, matchIndex) : { line: 1, column: 1 };
      push(pos.line, pos.column, "2300", `Duplicate identifier '${name}'.`);
    }
    if (!isSvelteFile(file) && !isSvelteModuleFile(file) && /\$(state|derived|effect|props|bindable|inspect)\s*\(/.test(stripped)) {
      const runeMatch = /\$(state|derived|effect|props|bindable|inspect)\s*\(/.exec(stripped);
      const pos = runeMatch ? positionAtOffset(starts, runeMatch.index) : { line: 1, column: 1 };
      push(pos.line, pos.column, "rune-outside-svelte-module", `$${runeMatch?.[1] ?? "state"} is only available in .svelte files and .svelte.ts rune modules`);
    }
    // Unresolved relative imports, with the SvelteKit $types disk exception.
    const importRe = /\bimport\s+(?:type\s+)?(?:[\s\S]*?\sfrom\s+)?["']([^"']+)["']/g;
    const importText = text;
    let m;
    while ((m = importRe.exec(importText)) !== null) {
      const spec = m[1];
      if (!spec.startsWith(".")) continue;
      if (!resolveRelativeImport(file, spec, shard)) {
        const pos = positionAtOffset(starts, m.index);
        push(pos.line, pos.column, "TS2307", `Cannot find module '${spec}' or its corresponding type declarations.`);
      }
    }
  }
  return dedupeDiagnostics(diagnostics);
}

function svelteFallbackDiagnostics(file, text) {
  const diagnostics = [];
  const starts = lineStartsOf(text);
  const push = (offset, id, message) => {
    const pos = positionAtOffset(starts, offset);
    diagnostics.push({ path: file, line: pos.line, column: pos.column, id, message, relatedLocations: [] });
  };
  const scripts = extractSvelteScripts(text);
  for (const script of scripts) {
    const stripped = stripCommentsAndStrings(script.content);
    const derivedRe = /let\s+([A-Za-z_$][\w$]*)\s*=\s*\$derived\s*\(/g;
    let m;
    while ((m = derivedRe.exec(stripped)) !== null) {
      const name = m[1];
      const after = stripped.slice(m.index + m[0].length);
      const assignRe = new RegExp(`\\b${name}\\s*=(?![=>])`);
      const assign = assignRe.exec(after);
      if (assign) push(script.start + m.index + m[0].length + assign.index, "derived-reassigned", `$derived value '${name}' cannot be reassigned`);
    }
  }
  const withoutScripts = text.replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi, (whole) => " ".repeat(whole.length));
  const withoutStyle = withoutScripts.replace(/<style\b[^>]*>[\s\S]*?<\/style>/gi, (whole) => " ".repeat(whole.length));
  const voidTags = new Set(["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"]);
  const tagRe = /<([A-Za-z][\w.-]*)((?:\s[^>]*?)?)(\/?)>/g;
  let tm;
  while ((tm = tagRe.exec(withoutStyle)) !== null) {
    const tag = tm[1].toLowerCase();
    if (voidTags.has(tag) || tm[3] === "/") continue;
    if (!new RegExp(`</${tm[1]}>`, "i").test(withoutStyle.slice(tm.index))) {
      push(tm.index, "unclosed-tag", `<${tm[1]}> is not closed`);
    }
  }
  return diagnostics;
}

function dedupeDiagnostics(diagnostics) {
  const seen = new Set();
  const out = [];
  for (const d of diagnostics) {
    const key = `${d.path}|${d.line}|${d.column}|${d.id}|${d.message}`;
    if (seen.has(key)) continue;
    seen.add(key);
    out.push(d);
  }
  return out;
}

function resolveRelativeImport(fromFile, spec, shard) {
  const extensions = ["", ".ts", ".tsx", ".mts", ".cts", ".d.ts", ".js", ".jsx", ".mjs", ".cjs", ".svelte", ".svelte.ts", ".svelte.js", ".json"];
  const direct = path.resolve(path.dirname(fromFile), spec);
  const bases = [direct];
  if (spec.endsWith(".js")) bases.push(direct.slice(0, -3) + ".ts", direct.slice(0, -3) + ".tsx", direct.slice(0, -3) + ".d.ts");
  if (spec.endsWith(".mjs")) bases.push(direct.slice(0, -4) + ".mts");
  if (spec.endsWith(".cjs")) bases.push(direct.slice(0, -4) + ".cts");
  for (const base of bases) {
    for (const ext of extensions) {
      const candidate = base + ext;
      if (isFile(candidate)) return candidate;
      const overlay = shard ? overlayTextFor(shard, shard.mode, candidate) : undefined;
      if (typeof overlay === "string") return candidate;
    }
    for (const ext of extensions.slice(1)) {
      const index = path.join(base, `index${ext}`);
      if (isFile(index)) return index;
    }
  }
  // SvelteKit generated types: ./$types beside a route file lives under
  // .svelte-kit/types/<route directory relative to the project root>.
  if (shard && (spec === "./$types" || spec === "../$types" || spec.endsWith("/$types"))) {
    const roots = [shard.projectRoot, shard.repoRoot];
    for (const root of roots) {
      if (!root) continue;
      const relDir = relTo(root, path.resolve(path.dirname(fromFile), spec.replace(/\$types$/, "")));
      const candidates = [
        path.join(root, ".svelte-kit", "types", relDir, "$types.d.ts"),
        path.join(root, ".svelte-kit", "types", relTo(root, path.dirname(fromFile)), "$types.d.ts"),
        path.join(path.dirname(fromFile), ".svelte-kit", "types", "$types.d.ts"),
      ];
      for (const candidate of candidates) if (isFile(candidate)) return candidate;
    }
  }
  return null;
}

// ---------------------------------------------------------------------------
// TypeScript diagnostics through the language service
// ---------------------------------------------------------------------------

function tsDiagnosticToError(ts, shard, file, diagnostic, serviceText) {
  const start = diagnostic.start ?? 0;
  const sourceFile = diagnostic.file;
  let line = 1;
  let column = 1;
  if (sourceFile && typeof sourceFile.getLineAndCharacterOfPosition === "function") {
    const pos = sourceFile.getLineAndCharacterOfPosition(start);
    line = pos.line + 1;
    column = pos.character + 1;
  }
  const originalFile = file;
  const rawText = overlayTextFor(shard, shard.mode, originalFile) ?? safeRead(originalFile) ?? serviceText;
  const transformed = rawText === null ? null : transformForTypeScript(shard.pkgs, shard, originalFile, rawText);
  if (transformed?.preludeLines) {
    line -= transformed.preludeLines;
    if (line < 1) return null;
  } else if (transformed?.decoded) {
    const mapped = mapGeneratedPosition(transformed.decoded, line, column);
    line = mapped.line;
    column = mapped.column;
  }
  const message = ts.flattenDiagnosticMessageText(diagnostic.messageText, "\n");
  const related = [];
  for (const rel of diagnostic.relatedInformation ?? []) {
    let relLine = 1;
    let relCol = 1;
    const relFile = rel.file?.fileName ?? originalFile;
    if (rel.file && typeof rel.file.getLineAndCharacterOfPosition === "function") {
      const pos = rel.file.getLineAndCharacterOfPosition(rel.start ?? 0);
      relLine = pos.line + 1;
      relCol = pos.character + 1;
    }
    related.push({
      path: relFile,
      line: relLine,
      column: relCol,
      message: ts.flattenDiagnosticMessageText(rel.messageText, "\n"),
    });
  }
  return {
    path: originalFile,
    line: Math.max(1, line),
    column: Math.max(1, column),
    id: `TS${diagnostic.code}`,
    message,
    relatedLocations: related,
  };
}

function safeRead(file) {
  try { return readText(file); } catch { return null; }
}

function typescriptDiagnostics(shard, file, options) {
  const ts = shard.pkgs.ts;
  if (!ts) return null;
  const { leaf } = optionsForFile(shard, file);
  const service = serviceForShardLeaf(shard, leaf);
  if (!service) return null;
  shard.extraFiles.add(canonical(file));
  const diagnostics = [];
  let sourceFile = null;
  try { sourceFile = service.getProgram()?.getSourceFile(file) ?? null; } catch { sourceFile = null; }
  if (!sourceFile) {
    // The file is not a program root (for example a .svelte component the
    // parsed tsconfig did not list). Parse its transformed text directly so
    // syntax errors still surface; semantic types need the full program.
    const overlay = overlayTextFor(shard, shard.mode, file);
    const rawText = overlay === undefined ? safeRead(file) : overlay;
    if (rawText === null) return diagnostics;
    const transformed = transformForTypeScript(shard.pkgs, shard, file, rawText);
    const parsed = ts.createSourceFile(file, transformed.text, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX);
    for (const d of parsed.parseDiagnostics ?? []) {
      const mapped = tsDiagnosticToError(ts, shard, file, { ...d, file: parsed }, transformed.text);
      if (mapped) diagnostics.push(mapped);
    }
    return dedupeDiagnostics(diagnostics);
  }
  const serviceText = sourceFile.text ?? null;
  try {
    for (const d of service.getSyntacticDiagnostics(file)) {
      const mapped = tsDiagnosticToError(ts, shard, file, d, serviceText);
      if (mapped) diagnostics.push(mapped);
    }
  } catch { /* fall through with what was collected */ }
  const plainJs = isPlainJs(file);
  const wantSemantic = !plainJs || options.checkJs === true;
  if (wantSemantic) {
    try {
      for (const d of service.getSemanticDiagnostics(file)) {
        // Transformed .svelte output references svelte2tsx helper globals;
        // unresolved-helper noise is an artifact of the transform, not the
        // component source.
        if (isSvelteFile(file) && (d.code === 2304 || d.code === 2552)) {
          const text = ts.flattenDiagnosticMessageText(d.messageText, " ");
          if (/'(svelteHTML|__sveltets_)/.test(text)) continue;
        }
        const mapped = tsDiagnosticToError(ts, shard, file, d, serviceText);
        if (mapped) diagnostics.push(mapped);
      }
    } catch { /* fall through with what was collected */ }
  }
  return dedupeDiagnostics(diagnostics);
}

function importersOf(shard, targetFile) {
  const ts = shard.pkgs.ts;
  const { leaf } = optionsForFile(shard, targetFile);
  const service = serviceForShardLeaf(shard, leaf);
  const program = service?.getProgram();
  if (!ts || !program) return [];
  const target = canonical(targetFile);
  const importers = [];
  for (const sourceFile of program.getSourceFiles()) {
    if (canonical(sourceFile.fileName) === target) continue;
    let imports = false;
    const visit = (node) => {
      if (imports) return;
      if (ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) {
        const spec = node.moduleSpecifier?.text;
        if (spec && spec.startsWith(".")) {
          const resolved = resolveRelativeImport(sourceFile.fileName, spec, shard);
          if (resolved && canonical(resolved) === target) imports = true;
          return;
        }
      }
      ts.forEachChild(node, visit);
    };
    visit(sourceFile);
    if (imports) importers.push(sourceFile.fileName);
  }
  return importers;
}

// ---------------------------------------------------------------------------
// Baseline subtraction (introduced-errors only)
// ---------------------------------------------------------------------------

function gitHeadText(repoRoot, file, cache) {
  const key = canonical(file);
  if (cache.has(key)) return cache.get(key);
  let text = null;
  try {
    const relative = relTo(repoRoot, file);
    if (relative.startsWith("..") || path.isAbsolute(relative)) throw new Error("outside repo");
    text = execFileSync("git", ["show", `HEAD:${relative}`], {
      cwd: repoRoot,
      encoding: "utf8",
      maxBuffer: MAX_BASELINE_BYTES,
      stdio: ["ignore", "pipe", "ignore"],
    });
    if (text.length > MAX_BASELINE_BYTES) text = null;
  } catch {
    text = null;
  }
  cache.set(key, text);
  return text;
}

function baselineTextFor(shard, file, params, gitCache) {
  const key = canonical(file);
  const fromParams = params.baselineFiles && typeof params.baselineFiles === "object"
    ? params.baselineFiles[file] ?? params.baselineFiles[key] ?? params.baselineFiles[relTo(shard.repoRoot, file)]
    : undefined;
  if (typeof fromParams === "string") return fromParams;
  if (fromParams === null) return null;
  if (shard.overlays.has(key)) {
    // The candidate overlay is not on disk yet, so disk text is the baseline.
    return safeRead(file);
  }
  if (params.introducedOnly === false) return null;
  return gitHeadText(shard.repoRoot, file, gitCache);
}

function normalizeMessage(message) {
  return String(message ?? "").trim().replace(/\s+/g, " ");
}

function subtractBaseline(current, baseline) {
  const counts = new Map();
  for (const d of baseline) {
    const key = `${d.id}|${normalizeMessage(d.message)}`;
    counts.set(key, (counts.get(key) ?? 0) + 1);
  }
  return current.filter((d) => {
    const key = `${d.id}|${normalizeMessage(d.message)}`;
    const remaining = counts.get(key) ?? 0;
    if (remaining > 0) {
      counts.set(key, remaining - 1);
      return false;
    }
    return true;
  });
}

// ---------------------------------------------------------------------------
// SvelteKit stale generated types
// ---------------------------------------------------------------------------

function isRouteFile(file) {
  const base = path.basename(String(file));
  return /^\+(page|layout|server)\./.test(base);
}

function svelteKitTypesDir(root) {
  const dir = path.join(root, ".svelte-kit", "types");
  return isDirectory(dir) ? dir : null;
}

function snapshotSvelteKit(root) {
  const dir = svelteKitTypesDir(root);
  const types = new Map();
  let newestMtime = 0;
  if (dir) {
    const stack = [dir];
    while (stack.length > 0) {
      const current = stack.pop();
      let entries = [];
      try { entries = fs.readdirSync(current, { withFileTypes: true }); } catch { entries = []; }
      for (const entry of entries) {
        const full = path.join(current, entry.name);
        if (entry.isDirectory()) stack.push(full);
        else if (entry.name === "$types.d.ts" && isFile(full)) {
          try { newestMtime = Math.max(newestMtime, fs.statSync(full).mtimeMs); } catch { /* ignore */ }
          types.set(canonical(full), hashText(safeRead(full) ?? ""));
        }
      }
    }
  }
  return { types, newestMtime, routeHashes: new Map() };
}

function routeTypesMissing(shard, routeFile) {
  const resolved = resolveRelativeImport(routeFile, "./$types", shard);
  return !resolved;
}

function svelteKitAdvisory(shard, requestedFiles) {
  const routes = requestedFiles.filter((f) => isRouteFile(f));
  if (routes.length === 0) return null;
  const roots = [shard.projectRoot, shard.repoRoot].filter((r, i, arr) => r && arr.indexOf(r) === i);
  let dirRoot = roots.find((r) => svelteKitTypesDir(r));
  if (!dirRoot) {
    return "run svelte-kit sync: .svelte-kit/types was not found for the changed route files";
  }
  const current = snapshotSvelteKit(dirRoot);
  const snapshot = shard.svelteKitSnapshot;
  const routeHashes = new Map();
  for (const route of routes) routeHashes.set(canonical(route), hashText(safeRead(route) ?? shard.overlays.get(canonical(route)) ?? ""));
  let stale = false;
  let why = "";
  if (snapshot) {
    for (const route of routes) {
      const before = snapshot.routeHashes.get(canonical(route));
      if (before !== undefined && before !== routeHashes.get(canonical(route))) {
        stale = true;
        why = "route files changed since .svelte-kit/types was generated";
        break;
      }
    }
  }
  if (!stale) {
    for (const route of routes) {
      if (routeTypesMissing(shard, route)) {
        stale = true;
        why = "generated $types are missing for a changed route file";
        break;
      }
    }
  }
  shard.svelteKitSnapshot = { types: current.types, newestMtime: current.newestMtime, routeHashes };
  return stale ? `run svelte-kit sync: ${why}` : null;
}

// ---------------------------------------------------------------------------
// check
// ---------------------------------------------------------------------------

function collectForFile(shard, file, pkgs) {
  const overlay = overlayTextFor(shard, shard.mode, file);
  if (overlay === null) return { diagnostics: [], checked: false };
  const text = overlay === undefined ? safeRead(file) : overlay;
  if (text === null) return { diagnostics: [], checked: false };
  const { options } = optionsForFile(shard, file);
  if (isPlainJs(file) && !options?.allowJs) return { diagnostics: [], checked: false };
  shard.extraFiles.add(canonical(file));
  const diagnostics = [];
  let componentFatal = false;
  if (isSvelteFile(file) || isSvelteModuleFile(file)) {
    const compiled = svelteCompileDiagnostics(pkgs, file, text);
    diagnostics.push(...compiled.diagnostics);
    // A fatal template compile is authoritative for a component: the
    // svelte2tsx output of unparseable markup only adds duplicate noise.
    componentFatal = isSvelteFile(file) && compiled.fatal;
  }
  if (componentFatal) {
    return { diagnostics: dedupeDiagnostics(diagnostics), checked: true };
  }
  if (pkgs.ts) {
    const tsDiagnostics = typescriptDiagnostics(shard, file, options);
    if (tsDiagnostics) diagnostics.push(...tsDiagnostics);
    else diagnostics.push(...fallbackDiagnostics(shard, file, text, options));
  } else {
    diagnostics.push(...fallbackDiagnostics(shard, file, text, options));
  }
  // Runes are only valid in .svelte components and .svelte.ts rune modules.
  // Ambient svelte types can make a plain-file rune call resolve in the
  // program, so refuse it explicitly unless the file declares the rune.
  if (!isSvelteFile(file) && !isSvelteModuleFile(file)) {
    const stripped = stripCommentsAndStrings(text);
    const runeCall = /\$(state|derived|effect|props|bindable|inspect)\s*\(/.exec(stripped);
    const declaresRune = runeCall && new RegExp(`\\b(?:function|const|let|var)\\s+\\$${runeCall[1]}\\b`).test(stripped);
    if (runeCall && !declaresRune) {
      const pos = positionAtOffset(lineStartsOf(text), runeCall.index);
      diagnostics.push({
        path: file,
        line: pos.line,
        column: pos.column,
        id: "rune-outside-svelte-module",
        message: `$${runeCall[1]} is only available in .svelte files and .svelte.ts rune modules`,
        relatedLocations: [],
      });
    }
  }
  return { diagnostics: dedupeDiagnostics(diagnostics), checked: true };
}

function statSignature(file) {
  try {
    const st = fs.statSync(file);
    return `${st.mtimeMs}:${st.size}`;
  } catch {
    return "missing";
  }
}

function refreshDiskVersions(shard, requestedFiles = []) {
  for (const file of requestedFiles) {
    const canon = canonical(file);
    shard.versions.delete(`${canon}|current`);
    shard.diskStats.delete(canon);
  }
  for (const [canon, prevSig] of [...shard.diskStats.entries()]) {
    if (shard.overlays.has(canon)) continue;
    if (canon.includes(`${path.sep}node_modules${path.sep}`) || canon.includes("/node_modules/")) continue;
    const nextSig = statSignature(canon);
    if (nextSig !== prevSig) {
      shard.versions.delete(`${canon}|current`);
      shard.diskStats.delete(canon);
    }
  }
}

async function handleCheck(worker, params) {
  const files = Array.isArray(params.files) ? params.files.filter((f) => typeof f === "string") : [];
  if (files.length > MAX_FILES_PER_REQUEST) {
    throw Object.assign(new Error(`too many files in one check request: ${files.length}`), { code: "bad-request" });
  }
  const shard = worker.getShard(params);
  refreshDiskVersions(shard, files);
  if (params.overlays && typeof params.overlays === "object") applyOverlays(shard, params.overlays, shard.overlays);
  const pkgs = shard.pkgs;
  const needsSvelte = files.some((f) => isSvelteFile(f) || isSvelteModuleFile(f)) || params.hasSvelte === true;
  const warnings = [...new Set(shard.warnings)];
  for (const error of shard.expansionErrors) {
    warnings.push(`${error.id}: ${error.message}`);
  }
  // Expansion failures are errors in their own right.
  const expansionDiagnostics = shard.expansionErrors.map((error) => ({
    path: error.path,
    line: 1,
    column: 1,
    id: error.id,
    message: error.message,
    relatedLocations: [],
  }));

  let filesChecked = 0;
  let current = [...expansionDiagnostics];
  shard.mode = "current";
  const perFile = new Map();
  for (const file of files) {
    const result = collectForFile(shard, file, pkgs);
    if (result.checked) filesChecked += 1;
    perFile.set(canonical(file), result.diagnostics);
    current.push(...result.diagnostics);
  }
  // Ambient .d.ts changes reach their importers.
  const dtsFiles = files.filter((f) => /\.d\.ts$/i.test(f)) ;
  if (pkgs.ts && shard.mode === "current") {
    for (const dts of dtsFiles) {
      for (const importer of importersOf(shard, dts)) {
        if (perFile.has(canonical(importer))) continue;
        const result = collectForFile(shard, importer, pkgs);
        if (result.checked) {
          perFile.set(canonical(importer), result.diagnostics);
          current.push(...result.diagnostics);
        }
      }
    }
  }

  // Baseline subtraction when a baseline text is available per file.
  const gitCache = new Map();
  let baseline = [];
  const baselineByFile = new Map();
  let anyBaseline = false;
  for (const file of files) {
    const text = baselineTextFor(shard, file, params, gitCache);
    if (text === null || text === undefined) continue;
    anyBaseline = true;
    baselineByFile.set(canonical(file), text);
  }
  if (anyBaseline) {
    try {
      shard.mode = "baseline";
      shard.baselineOverlays = new Map();
      for (const [key, text] of baselineByFile) shard.baselineOverlays.set(key, text);
      for (const key of [...shard.versions.keys()]) if (key.endsWith("|baseline")) shard.versions.delete(key);
      for (const file of files) {
        if (!baselineByFile.has(canonical(file))) continue;
        const result = collectForFile(shard, file, pkgs);
        baseline.push(...result.diagnostics);
      }
    } finally {
      shard.mode = "current";
      shard.baselineOverlays = new Map();
    }
    current = subtractBaseline(current, baseline);
  }

  const kitAdvisory = svelteKitAdvisory(shard, files);
  let advisory = prerequisiteAdvisory(pkgs, needsSvelte);
  if (kitAdvisory && !advisory) advisory = kitAdvisory;
  else if (kitAdvisory) warnings.push(kitAdvisory);

  const errors = current.map((d) => ({
    path: d.path,
    line: d.line,
    column: d.column,
    id: d.id,
    message: d.message,
    ...(d.relatedLocations && d.relatedLocations.length ? { relatedLocations: d.relatedLocations } : {}),
  }));
  return { errors, filesChecked, prerequisiteAdvisory: advisory, warnings };
}

// ---------------------------------------------------------------------------
// outline and refs
// ---------------------------------------------------------------------------

function declarationNameList(ts, node) {
  const names = [];
  if (!node) return names;
  if (ts.isIdentifier(node)) names.push(node.text);
  else if (ts.isObjectBindingPattern(node) || ts.isArrayBindingPattern(node)) {
    for (const el of node.elements) if (ts.isBindingElement(el)) names.push(...declarationNameList(ts, el.name));
  }
  return names;
}

function outlineForText(ts, filePath, text, typesOnly) {
  const entries = [];
  const push = (line, column, kind, name, exported) => {
    entries.push({ line, column, kind, name, exported });
  };
  if (ts && typeof ts.createSourceFile === "function") {
    const sourceFile = ts.createSourceFile(filePath, text, ts.ScriptTarget.Latest, true, ts.ScriptKind.TS);
    const isExported = (node) => Array.isArray(node.modifiers) && node.modifiers.some((m) => m.kind === ts.SyntaxKind.ExportKeyword);
    const visitMembers = (owner) => {
      if (!owner.members) return;
      for (const member of owner.members) {
        if (!member.name || !member.name.text) continue;
        const pos = sourceFile.getLineAndCharacterOfPosition(member.getStart(sourceFile));
        if (ts.isMethodSignature(member) || ts.isMethodDeclaration(member)) push(pos.line + 1, pos.character + 1, "method", member.name.text, false);
        else if (ts.isPropertySignature(member) || ts.isPropertyDeclaration(member)) push(pos.line + 1, pos.character + 1, "property", member.name.text, false);
        else if (ts.isGetAccessorDeclaration(member)) push(pos.line + 1, pos.character + 1, "getter", member.name.text, false);
        else if (ts.isSetAccessorDeclaration(member)) push(pos.line + 1, pos.character + 1, "setter", member.name.text, false);
      }
    };
    for (const node of sourceFile.statements) {
      const exported = isExported(node);
      if (ts.isVariableStatement(node)) {
        if (typesOnly) continue;
        for (const decl of node.declarationList.declarations) {
          const pos = sourceFile.getLineAndCharacterOfPosition(decl.getStart(sourceFile));
          const kind = (node.declarationList.flags & ts.NodeFlags.Const) !== 0 ? "const" : (node.declarationList.flags & ts.NodeFlags.Let) !== 0 ? "let" : "var";
          for (const name of declarationNameList(ts, decl.name)) push(pos.line + 1, pos.character + 1, kind, name, exported);
        }
      } else if (ts.isFunctionDeclaration(node) && node.name) {
        if (!typesOnly) {
          const pos = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile));
          push(pos.line + 1, pos.character + 1, "function", node.name.text, exported);
        }
      } else if (ts.isClassDeclaration(node) && node.name) {
        const pos = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile));
        push(pos.line + 1, pos.character + 1, "class", node.name.text, exported);
        visitMembers(node);
      } else if (ts.isInterfaceDeclaration(node)) {
        const pos = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile));
        push(pos.line + 1, pos.character + 1, "interface", node.name.text, exported);
        visitMembers(node);
      } else if (ts.isTypeAliasDeclaration(node)) {
        const pos = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile));
        push(pos.line + 1, pos.character + 1, "type", node.name.text, exported);
      } else if (ts.isEnumDeclaration(node)) {
        const pos = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile));
        push(pos.line + 1, pos.character + 1, "enum", node.name.text, exported);
      } else if (ts.isImportDeclaration(node) && !typesOnly) {
        const pos = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile));
        push(pos.line + 1, pos.character + 1, "import", node.moduleSpecifier?.text ?? "", false);
      }
    }
    return entries;
  }
  const stripped = stripCommentsAndStrings(text);
  const lineText = stripped.split("\n");
  const re = /^(\s*)(export\s+)?(const|let|var|function|class|interface|type|enum)\s+([A-Za-z_$][\w$]*)/gm;
  let m;
  while ((m = re.exec(stripped)) !== null) {
    const kind = m[3];
    if (typesOnly && !["interface", "type", "enum", "class"].includes(kind)) continue;
    const before = stripped.slice(0, m.index);
    const lineNo = before.split("\n").length;
    void lineText;
    push(lineNo, m[1].length + 1, kind, m[4], Boolean(m[2]));
  }
  return entries;
}

function handleOutline(worker, params) {
  const files = Array.isArray(params.files) ? params.files.filter((f) => typeof f === "string") : [];
  const typesOnly = params.typesOnly === true;
  const shard = worker.getShard(params);
  refreshDiskVersions(shard, files);
  if (params.overlays && typeof params.overlays === "object") applyOverlays(shard, params.overlays, shard.overlays);
  const parts = [];
  for (const file of files.slice(0, MAX_FILES_PER_REQUEST)) {
    const overlay = overlayTextFor(shard, "current", file);
    let text = overlay === undefined ? safeRead(file) : overlay;
    if (text === null) continue;
    const { options } = optionsForFile(shard, file);
    if (isPlainJs(file) && !options?.allowJs && !shard.pkgs.ts) continue;
    // One `path:line signature` line per declaration: the shape the engine's outline parser reads, with the
    // signature opening on its kind so the parser names the declaration kind from its first word.
    const rel = relTo(shard.repoRoot, file);
    const format = (entry, lineOffset) => `${rel}:${entry.line + lineOffset} ${entry.kind} ${entry.name}`;
    if (isSvelteFile(file)) {
      const scripts = extractSvelteScripts(text);
      const starts = lineStartsOf(text);
      const lines = [];
      for (const script of scripts) {
        const baseLine = positionAtOffset(starts, script.start).line;
        for (const entry of outlineForText(shard.pkgs.ts, file, script.content, typesOnly))
          lines.push(format(entry, baseLine - 1));
      }
      if (lines.length > 0) parts.push(lines.join("\n"));
    } else {
      const lines = outlineForText(shard.pkgs.ts, file, text, typesOnly).map((entry) => format(entry, 0));
      if (lines.length > 0) parts.push(lines.join("\n"));
    }
  }
  return { outline: parts.filter((p) => p.trim().length > 0).join("\n") };
}

function walkProjectFiles(root) {
  const out = [];
  const stack = [root];
  while (stack.length > 0 && out.length < MAX_WALK_FILES) {
    const dir = stack.pop();
    let entries = [];
    try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch { continue; }
    for (const entry of entries) {
      if (entry.name === "node_modules" || entry.name === ".git" || entry.name === ".svelte-kit") continue;
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) stack.push(full);
      else if (FRONTEND_EXTENSIONS.has(path.extname(entry.name).toLowerCase()) || isSvelteModuleFile(entry.name)) out.push(full);
      if (out.length >= MAX_WALK_FILES) break;
    }
  }
  return out;
}

function wordAt(text, line, column) {
  const lines = splitLines(text).lines;
  const lineText = lines[line - 1] ?? "";
  const index = Math.max(0, column - 1);
  const isWord = (c) => /[A-Za-z0-9_$]/.test(c ?? "");
  if (!isWord(lineText[index]) && !isWord(lineText[index - 1])) return null;
  let start = index;
  let end = index;
  while (start > 0 && isWord(lineText[start - 1])) start -= 1;
  while (end < lineText.length && isWord(lineText[end])) end += 1;
  const word = lineText.slice(start, end);
  return word.length ? { word, start: start + 1 } : null;
}

function fallbackRefs(shard, filePath, line, column, maxRefs) {
  const text = safeRead(filePath) ?? shard.overlays.get(canonical(filePath)) ?? "";
  const found = wordAt(text, line, column);
  if (!found) return [];
  const pattern = new RegExp(`\\b${found.word.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}\\b`, "g");
  const files = new Set([canonical(filePath), ...walkProjectFiles(shard.projectRoot).map((f) => canonical(f))]);
  const refs = [];
  const declRe = new RegExp(`\\b(?:const|let|var|function|class|interface|type|enum)\\s+${found.word.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}\\b`);
  for (const file of files) {
    if (refs.length >= maxRefs) break;
    const content = shard.overlays.get(file) ?? safeRead(file);
    if (content === null || content === undefined) continue;
    const code = isSvelteFile(file)
      ? extractSvelteScripts(content).map((s) => s.content).join("\n")
      : content;
    const codeLines = code.split("\n");
    for (let idx = 0; idx < codeLines.length; idx++) {
      const lineText = codeLines[idx];
      pattern.lastIndex = 0;
      let m;
      while ((m = pattern.exec(lineText)) !== null) {
        const kind = declRe.test(lineText) && refs.every((r) => r.kind !== "definition") ? "definition" : "reference";
        refs.push({ path: file, line: idx + 1, column: m.index + 1, lineText: lineText.trim(), kind });
        if (refs.length >= maxRefs) break;
      }
      if (refs.length >= maxRefs) break;
    }
  }
  refs.sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : a.line - b.line || a.column - b.column));
  return refs.slice(0, maxRefs);
}

function handleRefs(worker, params) {
  const filePath = typeof params.filePath === "string" ? params.filePath : "";
  const line = Math.max(1, Number(params.line ?? 1) || 1);
  const column = Math.max(1, Number(params.column ?? 1) || 1);
  const maxRefs = Math.min(1000, Math.max(1, Number(params.maxRefs ?? 100) || 100));
  if (!filePath) return { refs: [] };
  const shard = worker.getShard(params);
  refreshDiskVersions(shard, [filePath]);
  if (params.overlays && typeof params.overlays === "object") applyOverlays(shard, params.overlays, shard.overlays);
  const ts = shard.pkgs.ts;
  if (ts && !isSvelteFile(filePath) && !isSvelteModuleFile(filePath)) {
    try {
      const { leaf } = optionsForFile(shard, filePath);
      const service = serviceForShardLeaf(shard, leaf);
      shard.extraFiles.add(canonical(filePath));
      const sourceFile = service.getProgram()?.getSourceFile(filePath);
      if (sourceFile) {
        const starts = lineStartsOf(sourceFile.text);
        const offset = (starts[line - 1] ?? 0) + (column - 1);
        const entries = service.findReferences(filePath, offset) ?? [];
        const refs = [];
        for (const entry of entries) {
          const entryFile = entry.fileName;
          const entrySource = service.getProgram()?.getSourceFile(entryFile);
          if (!entrySource) continue;
          const pos = entrySource.getLineAndCharacterOfPosition(entry.textSpan.start);
          const entryText = entrySource.text;
          const kind = entry.isDefinition ? "definition" : "reference";
          const lineText = splitLines(entryText).lines[pos.line] ?? "";
          refs.push({ path: entryFile, line: pos.line + 1, column: pos.character + 1, lineText: lineText.trim(), kind });
          if (refs.length >= maxRefs) break;
        }
        if (refs.length > 0) {
          refs.sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : a.line - b.line || a.column - b.column));
          return { refs: refs.slice(0, maxRefs) };
        }
      }
    } catch { /* fall through to the word scan */ }
  }
  return { refs: fallbackRefs(shard, filePath, line, column, maxRefs) };
}

// ---------------------------------------------------------------------------
// scan, mergeThreeWay, shard lifecycle, and the RPC loop
// ---------------------------------------------------------------------------

function handleScan(worker, params) {
  const files = Array.isArray(params.files) ? params.files.filter((f) => typeof f === "string") : [];
  const shard = worker.getShard(params);
  refreshDiskVersions(shard, files);
  if (params.overlays && typeof params.overlays === "object") applyOverlays(shard, params.overlays, shard.overlays);
  const scans = [];
  for (const file of files.slice(0, MAX_FILES_PER_REQUEST)) {
    const overlay = overlayTextFor(shard, "current", file);
    const text = overlay === undefined ? safeRead(file) : overlay;
    if (text === null) continue;
    const scan = scanSource(file, text, shard.pkgs.ts);
    scans.push({
      path: relTo(shard.repoRoot, file),
      imports: scan.imports,
      exports: scan.exports,
      declaresContract: scan.declaresContract,
      lineCount: scan.lineCount,
      isGeneratedClient: scan.isGeneratedClient,
      clientGeneratorHint: scan.clientGeneratorHint,
    });
  }
  return { scans };
}

async function handleMergeThreeWay(worker, params) {
  const filePath = typeof params.filePath === "string" ? params.filePath : "";
  if (!filePath) throw Object.assign(new Error("mergeThreeWay requires filePath"), { code: "bad-request" });
  const shard = worker.getShard(params);
  const pkgs = shard.pkgs;
  const merged = scannerMergeThreeWay(filePath, params.baseText ?? "", params.leftText ?? "", params.rightText ?? "", pkgs.ts);
  if (!merged.merged) return merged;
  // Semantic verification in the worker: a TypeScript parse plus duplicate
  // top-level binding check on the merged text (scanner already verified;
  // this pass runs against the consumer compiler when it is loaded so a
  // conflict the text pass cannot see still refuses cleanly).
  if (pkgs.ts && !isSvelteFile(filePath)) {
    const verify = semanticVerify(filePath, merged.mergedContent, pkgs.ts);
    if (!verify.ok) return { merged: false, mergedContent: null, conflictReason: verify.reason };
  }
  return merged;
}

export function createWorker() {
  const shards = new Map();
  let requests = 0;
  let lastPkgs = null;

  async function getPkgs(params) {
    const pkgs = await loadConsumerPackages(params.projectRoot ?? params.repoRoot ?? "", params.repoRoot ?? "");
    lastPkgs = pkgs;
    return pkgs;
  }

  const worker = {
    async getShardAsync(params) {
      const pkgs = await getPkgs(params);
      return worker.getShard(params, pkgs);
    },
    getShard(params, pkgsSync) {
      const projectRoot = params.projectRoot ?? params.repoRoot ?? "";
      const cacheKey = canonical(projectRoot || process.cwd());
      const existing = [...shards.values()].filter((s) => canonical(s.projectRoot) === cacheKey);
      const pkgs = pkgsSync ?? lastPkgs;
      // Fast path: return a shard whose leaf set matches the request.
      const requestedLeaves = new Set([
        ...(Array.isArray(params.tsconfigPaths) ? params.tsconfigPaths : []),
        ...(typeof params.tsconfigPath === "string" ? [params.tsconfigPath] : []),
      ]);
      for (const shard of existing) {
        if (requestedLeaves.size === 0) return shard;
        const shardLeaves = new Set(shard.leafPaths.map((l) => canonical(l)));
        if ([...requestedLeaves].some((r) => shardLeaves.has(canonical(r)))) return shard;
        // A requested solution root expands to leaves already held.
        const expanded = expandLeafTsconfigs(path.resolve([...requestedLeaves][0]));
        if (expanded.leaves.some((l) => shardLeaves.has(canonical(l)))) return shard;
      }
      const shard = createShardState(pkgs ?? { ts: null, svelteCompiler: null, svelte2tsx: null, tsVersion: null, svelteVersion: null, svelte2tsxVersion: null, found: {} }, params);
      shards.set(shard.shardKey, shard);
      return shard;
    },
    shardCount() { return shards.size; },
    async handle(request) {
      requests += 1;
      const method = request?.method;
      const params = request?.params && typeof request.params === "object" ? request.params : {};
      switch (method) {
        case "ping": {
          const pkgs = await getPkgs(params);
          return { pong: true, pid: process.pid, nodeVersion: process.version, typescriptVersion: pkgs.tsVersion, svelteVersion: pkgs.svelteVersion };
        }
        case "stats": {
          const memory = process.memoryUsage();
          return {
            rssBytes: memory.rss,
            heapUsedBytes: memory.heapUsed,
            heapTotalBytes: memory.heapTotal,
            requests,
            shards: shards.size,
            nodeVersion: process.version,
            typescriptVersion: lastPkgs?.tsVersion ?? null,
            svelteVersion: lastPkgs?.svelteVersion ?? null,
          };
        }
        case "initShard": {
          const shard = await worker.getShardAsync(params);
          shard.svelteKitSnapshot = snapshotSvelteKit(shard.projectRoot);
          return {
            shardKey: shard.shardKey,
            leafTsconfigPaths: shard.leafPaths,
            compilerOptionsHash: shard.compilerOptionsHash,
            typescriptVersion: shard.pkgs.tsVersion,
            svelteVersion: shard.pkgs.svelteVersion,
            svelte2tsxVersion: shard.pkgs.svelte2tsxVersion,
            prerequisiteAdvisory: prerequisiteAdvisory(shard.pkgs, params.hasSvelte === true),
            warnings: [...new Set(shard.warnings)],
            errors: shard.expansionErrors,
          };
        }
        case "setOverlays": {
          const shard = await worker.getShardAsync(params);
          applyOverlays(shard, params.overlays ?? {}, shard.overlays);
          return { shardKey: shard.shardKey, overlayCount: shard.overlays.size };
        }
        case "dropShard": {
          let dropped = false;
          const key = typeof params.shardKey === "string" ? params.shardKey : null;
          for (const [id, shard] of [...shards.entries()]) {
            const matches = key
              ? id === key
              : (params.projectRoot || params.repoRoot || params.tsconfigPath)
                ? canonical(shard.projectRoot) === canonical(params.projectRoot ?? params.repoRoot ?? shard.projectRoot)
                : false;
            if (matches) { shards.delete(id); dropped = true; }
          }
          return { dropped };
        }
        case "check": {
          // Ensure packages for this project are loaded before shard use.
          await getPkgs(params);
          // Rebind shard packages when a different project returns.
          const shard = worker.getShard(params);
          if (shard.pkgs !== lastPkgs && lastPkgs) shard.pkgs = lastPkgs;
          return handleCheck(worker, params);
        }
        case "outline": {
          await getPkgs(params);
          const shard = worker.getShard(params);
          if (shard.pkgs !== lastPkgs && lastPkgs) shard.pkgs = lastPkgs;
          return handleOutline(worker, params);
        }
        case "refs": {
          await getPkgs(params);
          const shard = worker.getShard(params);
          if (shard.pkgs !== lastPkgs && lastPkgs) shard.pkgs = lastPkgs;
          return handleRefs(worker, params);
        }
        case "scan": {
          await getPkgs(params);
          const shard = worker.getShard(params);
          if (shard.pkgs !== lastPkgs && lastPkgs) shard.pkgs = lastPkgs;
          return handleScan(worker, params);
        }
        case "mergeThreeWay": {
          await getPkgs(params);
          return handleMergeThreeWay(worker, params);
        }
        default:
          throw Object.assign(new Error(`unknown method: ${String(method)}`), { code: "unknown-method" });
      }
    },
  };
  return worker;
}

function isMainModule() {
  try {
    if (!process.argv[1]) return false;
    const resolved = path.resolve(process.argv[1]);
    if (import.meta.url === pathToFileURL(resolved).href) return true;
    return import.meta.url === pathToFileURL(fs.realpathSync(resolved)).href;
  } catch {
    return false;
  }
}

if (isMainModule()) {
  const worker = createWorker();
  const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
  let queue = Promise.resolve();
  rl.on("line", (line) => {
    if (!line.trim()) return;
    queue = queue.then(async () => {
      let request = null;
      try {
        request = JSON.parse(line);
      } catch {
        process.stdout.write(JSON.stringify({ id: null, ok: false, error: { code: "bad-json", message: "request line is not JSON" } }) + "\n");
        return;
      }
      const id = request?.id ?? null;
      try {
        const result = await worker.handle(request);
        process.stdout.write(JSON.stringify({ id, ok: true, result }) + "\n");
      } catch (error) {
        process.stdout.write(JSON.stringify({
          id,
          ok: false,
          error: { code: String(error?.code ?? "worker-error"), message: String(error?.message ?? error) },
        }) + "\n");
      }
    });
  });
}
