// Warm ESLint runner for Fuse frontend sidecars.
// Speaks line-delimited JSON RPC over stdio (see contracts.md S13):
//   request  {"id":1,"method":"lint","params":{"projectRoot":"...","files":["..."]}}
//   response {"id":1,"ok":true,"result":{"errors":[...],"filesChecked":0,"prerequisiteAdvisory":null,"warnings":[]}}
// Methods: lint, fix, ping, stats. Loads the consumer project's own eslint
// (v9/v10 flat config) from <projectRoot>/node_modules with a content cache
// stored outside the working tree, recycles the instance when the flat
// config, a local plugin file, package.json, or a tsconfig file changes, and
// recycles again when an imported dependency source of a linted file changes
// so typed linting (projectService) sees fresh program state. Method "fix"
// only proposes in-memory fixes: it never writes the working tree. A fix is
// verified only when the fixed text parses (ts.createSourceFile, or
// svelte/compiler parse for .svelte) and re-linting it strictly decreases
// the severity-2 error count for that file.
import { createHash } from "node:crypto";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import * as readline from "node:readline";
import { createRequire } from "node:module";
import { pathToFileURL } from "node:url";

const CONFIG_FILE_NAMES = [
  "eslint.config.js",
  "eslint.config.mjs",
  "eslint.config.cjs",
  "eslint.config.ts",
  "eslint.config.mts",
  "eslint.config.cts",
];
const SOURCE_EXTENSIONS = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte", ".json"];
const MAX_HASH_BYTES = 5 * 1024 * 1024;
const MAX_DEPENDENCY_BYTES = 1024 * 1024;
const DEFAULT_MAX_WARNINGS = 200;
const DEFAULT_MAX_DEPENDENCY_FILES = 200;
const DEFAULT_MAX_DEPENDENCY_DEPTH = 4;

export function toForwardSlash(value) {
  return String(value).split(path.sep).join("/").replace(/\\/g, "/");
}

export function hashContent(text) {
  return createHash("sha256").update(String(text), "utf8").digest("hex");
}

function prerequisiteError(message) {
  const error = new Error(message);
  error.code = "PrerequisiteMissing";
  error.isPrerequisite = true;
  return error;
}

function invalidParamsError(message) {
  const error = new Error(message);
  error.code = "InvalidParams";
  return error;
}

function readTextBounded(filePath, maxBytes, io) {
  try {
    const stat = io.statSync(filePath);
    if (!stat.isFile() || stat.size > maxBytes) return null;
    return io.readFileSync(filePath, "utf8");
  } catch {
    return null;
  }
}

function hashFileBounded(filePath, io) {
  try {
    const stat = io.statSync(filePath);
    if (!stat.isFile()) return null;
    if (stat.size > MAX_HASH_BYTES) return `large:${stat.size}:${Math.trunc(stat.mtimeMs)}`;
    return hashContent(io.readFileSync(filePath, "utf8"));
  } catch {
    return null;
  }
}

// Relative module specifiers named by import, export-from, side-effect
// import, dynamic import, or require calls in one source text.
export function extractRelativeSpecifiers(text) {
  const patterns = [
    /\b(?:import|export)\b[^;'"]*?\bfrom\s*["'](\.[^"']+)["']/g,
    /\bimport\s*["'](\.[^"']+)["']/g,
    /\bimport\(\s*["'](\.[^"']+)["']\s*\)/g,
    /\brequire\(\s*["'](\.[^"']+)["']\s*\)/g,
  ];
  const found = [];
  for (const pattern of patterns) {
    let match;
    while ((match = pattern.exec(String(text))) !== null) {
      found.push({ specifier: match[1], index: match.index });
    }
  }
  found.sort((a, b) => a.index - b.index);
  const specifiers = [];
  const seen = new Set();
  for (const entry of found) {
    if (!seen.has(entry.specifier)) {
      seen.add(entry.specifier);
      specifiers.push(entry.specifier);
    }
  }
  return specifiers;
}

function existsAsFile(candidate, io = fs) {
  try {
    return io.statSync(candidate).isFile();
  } catch {
    return false;
  }
}

// Resolves one relative specifier against the importing file, probing the
// extensions TypeScript and Node loaders accept (including the ".js" names
// TypeScript emits for ".ts" sources). Returns an absolute path or null.
export function resolveRelativeFile(fromFile, specifier, exists = (candidate) => existsAsFile(candidate)) {
  const base = path.resolve(path.dirname(fromFile), specifier);
  const candidates = [base];
  for (const ext of SOURCE_EXTENSIONS) candidates.push(base + ext);
  if (base.endsWith(".js")) candidates.push(`${base.slice(0, -3)}.ts`, `${base.slice(0, -3)}.tsx`, `${base.slice(0, -3)}.mts`);
  if (base.endsWith(".mjs")) candidates.push(`${base.slice(0, -4)}.mts`);
  if (base.endsWith(".cjs")) candidates.push(`${base.slice(0, -4)}.cts`);
  for (const ext of SOURCE_EXTENSIONS) candidates.push(path.join(base, `index${ext}`));
  for (const candidate of candidates) {
    try {
      if (exists(candidate)) return candidate;
    } catch {
      // A probing predicate that throws counts as "does not exist".
    }
  }
  return null;
}

// Transitive relative-import closure of the given files, bounded by count
// and depth. Missing files contribute only themselves when they were named
// as start files; unresolved specifiers are skipped.
export function collectDependencyFiles(startFiles, options = {}) {
  const exists = options.exists ?? ((candidate) => existsAsFile(candidate));
  const readText = options.readText ?? ((candidate) => readTextBounded(candidate, MAX_DEPENDENCY_BYTES, fs));
  const maxFiles = options.maxFiles ?? DEFAULT_MAX_DEPENDENCY_FILES;
  const maxDepth = options.maxDepth ?? DEFAULT_MAX_DEPENDENCY_DEPTH;
  const found = new Map();
  const queue = [];
  for (const file of startFiles) {
    if (typeof file === "string" && file && !found.has(file)) {
      found.set(file, 0);
      queue.push([file, 0]);
    }
  }
  while (queue.length > 0 && found.size <= maxFiles) {
    const [file, depth] = queue.shift();
    if (depth >= maxDepth) continue;
    const text = readText(file);
    if (text === null) continue;
    for (const specifier of extractRelativeSpecifiers(text)) {
      const resolved = resolveRelativeFile(file, specifier, exists);
      if (resolved !== null && !found.has(resolved)) {
        found.set(resolved, depth + 1);
        queue.push([resolved, depth + 1]);
      }
    }
  }
  return [...found.keys()].sort();
}

// Every file whose content decides how ESLint loads and what typed linting
// sees: flat config files, local files the config imports (local plugins and
// shared config fragments), package.json, and tsconfig*.json files.
export function findConfigInputFiles(projectRoot, io = fs) {
  const inputs = new Set();
  const configFiles = [];
  for (const name of CONFIG_FILE_NAMES) {
    const candidate = path.join(projectRoot, name);
    if (io.existsSync(candidate)) {
      configFiles.push(candidate);
      inputs.add(candidate);
    }
  }
  const packageJson = path.join(projectRoot, "package.json");
  if (io.existsSync(packageJson)) inputs.add(packageJson);
  try {
    for (const entry of io.readdirSync(projectRoot, { withFileTypes: true })) {
      if (entry.isFile() && /^tsconfig.*\.json$/.test(entry.name)) {
        inputs.add(path.join(projectRoot, entry.name));
      }
    }
  } catch {
    // A missing project folder yields no tsconfig inputs; loading fails later
    // with a prerequisite advisory instead.
  }
  const queue = configFiles.map((file) => [file, 0]);
  while (queue.length > 0 && inputs.size <= 64) {
    const [file, depth] = queue.shift();
    if (depth >= 2) continue;
    const text = readTextBounded(file, MAX_DEPENDENCY_BYTES, io);
    if (text === null) continue;
    for (const specifier of extractRelativeSpecifiers(text)) {
      const resolved = resolveRelativeFile(file, specifier, (candidate) => existsAsFile(candidate, io));
      if (resolved !== null && !inputs.has(resolved)) {
        inputs.add(resolved);
        queue.push([resolved, depth + 1]);
      }
    }
  }
  return [...inputs].sort();
}

export function computeConfigHash(projectRoot, io = fs) {
  const lines = [];
  for (const file of findConfigInputFiles(projectRoot, io)) {
    const hash = hashFileBounded(file, io);
    if (hash !== null) lines.push(`${toForwardSlash(path.relative(projectRoot, file))}\0${hash}`);
  }
  return hashContent(lines.join("\n"));
}

export function countSeverity2(messages) {
  let count = 0;
  for (const message of messages ?? []) {
    if (message && message.severity === 2) count += 1;
  }
  return count;
}

// Maps ESLint results to the backend check shape: severity 2 becomes an
// error (rule id, or "eslint/fatal" for parse failures), severity 1 becomes
// a bounded warning string.
export function mapLintResults(results, maxWarnings = DEFAULT_MAX_WARNINGS) {
  const errors = [];
  const warnings = [];
  for (const result of results ?? []) {
    const filePath = result?.filePath ?? "";
    for (const message of result?.messages ?? []) {
      if (!message) continue;
      const line = Math.max(1, message.line ?? 1);
      const column = Math.max(1, message.column ?? 1);
      if (message.severity === 2) {
        errors.push({
          path: filePath,
          line,
          column,
          id: message.ruleId ?? "eslint/fatal",
          message: message.message ?? "",
          fromAnalyzer: true,
        });
      } else if (message.severity === 1 && warnings.length < maxWarnings) {
        warnings.push(`${filePath}:${line}:${column} ${message.message ?? ""} (${message.ruleId ?? "eslint"})`);
      }
    }
  }
  return { errors, warnings };
}

const TYPESCRIPT_EXTENSIONS = new Set([".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs"]);

// Syntax validation of fixed text: TypeScript parse diagnostics for script
// files, svelte/compiler parse for .svelte files. Returns true/false, or
// null when the file kind has no local validator (the caller then defers to
// the re-lint fatal-message check).
export function validateFixedSyntax(filePath, text, { typescript = null, svelteParse = null } = {}) {
  const lower = String(filePath).toLowerCase();
  if (lower.endsWith(".svelte")) {
    if (typeof svelteParse !== "function") return false;
    try {
      svelteParse(text);
      return true;
    } catch {
      return false;
    }
  }
  const extension = path.extname(lower);
  if (TYPESCRIPT_EXTENSIONS.has(extension)) {
    if (!typescript || typeof typescript.createSourceFile !== "function") return false;
    const scriptKind = extension === ".tsx" || extension === ".jsx"
      ? typescript.ScriptKind?.TSX
      : extension === ".js" || extension === ".jsx" || extension === ".mjs" || extension === ".cjs"
        ? typescript.ScriptKind?.JS
        : typescript.ScriptKind?.TS;
    const sourceFile = typescript.createSourceFile(filePath, text, typescript.ScriptTarget?.Latest, true, scriptKind);
    return !(sourceFile?.parseDiagnostics?.length > 0);
  }
  return null;
}

export function hasFatalMessage(messages) {
  return (messages ?? []).some((message) => message && (message.fatal === true || (message.severity === 2 && !message.ruleId)));
}

async function loadConsumerEslint(projectRoot) {
  const requireFromProject = createRequire(path.join(projectRoot, "package.json"));
  let resolved;
  try {
    resolved = requireFromProject.resolve("eslint");
  } catch {
    throw prerequisiteError(`eslint is not installed in '${projectRoot}'; run the package install before frontend lint checks`);
  }
  let version = null;
  try {
    version = requireFromProject("eslint/package.json")?.version ?? null;
  } catch {
    version = null;
  }
  const loaded = await import(pathToFileURL(resolved).href);
  const ESLintClass = loaded.ESLint ?? loaded.default?.ESLint ?? loaded.default;
  if (typeof ESLintClass !== "function") {
    throw prerequisiteError(`the eslint package in '${projectRoot}' does not export the ESLint class; ESLint v9 or v10 is required`);
  }
  return { ESLint: ESLintClass, version };
}

async function loadConsumerTypeScript(projectRoot) {
  const requireFromProject = createRequire(path.join(projectRoot, "package.json"));
  let resolved;
  try {
    resolved = requireFromProject.resolve("typescript");
  } catch {
    return null;
  }
  try {
    return requireFromProject(resolved);
  } catch {
    const loaded = await import(pathToFileURL(resolved).href);
    return loaded.default ?? loaded;
  }
}

async function loadConsumerSvelteCompiler(projectRoot) {
  const requireFromProject = createRequire(path.join(projectRoot, "package.json"));
  let resolved;
  try {
    resolved = requireFromProject.resolve("svelte/compiler");
  } catch {
    return null;
  }
  const loaded = await import(pathToFileURL(resolved).href);
  return typeof loaded.parse === "function" ? loaded.parse : null;
}

function defaultEslintCacheLocation(projectRoot, tmpDir) {
  const directory = path.join(tmpDir, "fuse-eslint-cache");
  return path.join(directory, `${hashContent(toForwardSlash(path.resolve(projectRoot))).slice(0, 16)}.eslintcache`);
}

export function createEslintRunner(deps = {}) {
  const loadEslint = deps.loadEslint ?? loadConsumerEslint;
  const loadTypeScript = deps.loadTypeScript ?? loadConsumerTypeScript;
  const loadSvelteCompiler = deps.loadSvelteCompiler ?? loadConsumerSvelteCompiler;
  const io = deps.io ?? fs;
  const tmpDir = deps.tmpDir ?? os.tmpdir();
  const maxWarnings = deps.maxWarnings ?? DEFAULT_MAX_WARNINGS;
  const states = new Map();
  let recycleCount = 0;

  function stateFor(projectRoot) {
    let state = states.get(projectRoot);
    if (!state) {
      state = {
        lintInstance: null,
        fixInstance: null,
        configHash: null,
        dependencyHashes: null,
        typescriptLoaded: false,
        typescript: null,
        svelteParseLoaded: false,
        svelteParse: null,
      };
      states.set(projectRoot, state);
    }
    return state;
  }

  function recycleInstances(state) {
    if (state.lintInstance !== null || state.fixInstance !== null) recycleCount += 1;
    state.lintInstance = null;
    state.fixInstance = null;
  }

  async function ensureInstances(projectRoot, state, wantFix) {
    const configHash = computeConfigHash(projectRoot, io);
    if (state.configHash !== null && state.configHash !== configHash) {
      recycleInstances(state);
    }
    state.configHash = configHash;
    if (state.lintInstance !== null && (!wantFix || state.fixInstance !== null)) return;
    const loaded = await loadEslint(projectRoot);
    const major = loaded?.version ? Number.parseInt(String(loaded.version), 10) : Number.NaN;
    if (Number.isFinite(major) && major < 9) {
      throw prerequisiteError(`ESLint ${loaded.version} in '${projectRoot}' is too old; ESLint v9 or v10 with flat config is required`);
    }
    const cacheLocation = defaultEslintCacheLocation(projectRoot, tmpDir);
    try {
      io.mkdirSync(path.dirname(cacheLocation), { recursive: true });
    } catch {
      // ESLint recreates the cache directory itself when it can.
    }
    const baseOptions = {
      cwd: projectRoot,
      cache: true,
      cacheStrategy: "content",
      cacheLocation,
    };
    if (state.lintInstance === null) {
      state.lintInstance = new loaded.ESLint({ ...baseOptions, fix: false });
    }
    if (wantFix && state.fixInstance === null) {
      state.fixInstance = new loaded.ESLint({ ...baseOptions, fix: true });
    }
  }

  // Typed linting reads the whole program, so a change in any imported
  // dependency source must drop the instance and let projectService rebuild
  // instead of reporting stale types.
  function refreshTypedLinting(projectRoot, state, files) {
    const dependencyFiles = collectDependencyFiles(files, {
      exists: (candidate) => existsAsFile(candidate, io),
      readText: (candidate) => readTextBounded(candidate, MAX_DEPENDENCY_BYTES, io),
    });
    const hashes = new Map();
    for (const file of dependencyFiles) {
      const hash = hashFileBounded(file, io);
      if (hash !== null) hashes.set(file, hash);
    }
    if (state.dependencyHashes === null) {
      state.dependencyHashes = hashes;
      return;
    }
    const changed = hashes.size !== state.dependencyHashes.size
      || [...hashes].some(([file, hash]) => state.dependencyHashes.get(file) !== hash);
    state.dependencyHashes = hashes;
    if (changed) recycleInstances(state);
  }

  async function loadTypeScriptFor(state, projectRoot) {
    if (!state.typescriptLoaded) {
      state.typescriptLoaded = true;
      try {
        state.typescript = await loadTypeScript(projectRoot);
      } catch {
        state.typescript = null;
      }
    }
    return state.typescript;
  }

  async function loadSvelteParseFor(state, projectRoot) {
    if (!state.svelteParseLoaded) {
      state.svelteParseLoaded = true;
      try {
        state.svelteParse = await loadSvelteCompiler(projectRoot);
      } catch {
        state.svelteParse = null;
      }
    }
    return state.svelteParse;
  }

  function advisoryResult(message) {
    return { errors: [], filesChecked: 0, prerequisiteAdvisory: message, warnings: [] };
  }

  function checkedParams(params) {
    const projectRoot = params?.projectRoot;
    if (typeof projectRoot !== "string" || projectRoot.length === 0) {
      throw invalidParamsError("eslint runner requires params.projectRoot");
    }
    const files = Array.isArray(params?.files) ? params.files.filter((file) => typeof file === "string" && file.length > 0) : [];
    return { projectRoot, files };
  }

  async function lint(params) {
    const { projectRoot, files } = checkedParams(params);
    if (files.length === 0) return { errors: [], filesChecked: 0, prerequisiteAdvisory: null, warnings: [] };
    const state = stateFor(projectRoot);
    try {
      await ensureInstances(projectRoot, state, false);
      refreshTypedLinting(projectRoot, state, files);
      await ensureInstances(projectRoot, state, false);
    } catch (error) {
      if (error?.isPrerequisite) return advisoryResult(error.message);
      throw error;
    }
    const results = await state.lintInstance.lintFiles(files);
    const mapped = mapLintResults(results, maxWarnings);
    return {
      errors: mapped.errors,
      filesChecked: results.length,
      prerequisiteAdvisory: null,
      warnings: mapped.warnings,
    };
  }

  async function fix(params) {
    const { projectRoot, files } = checkedParams(params);
    if (files.length === 0) {
      return { errors: [], filesChecked: 0, prerequisiteAdvisory: null, warnings: [], fixes: [] };
    }
    const state = stateFor(projectRoot);
    try {
      await ensureInstances(projectRoot, state, true);
      refreshTypedLinting(projectRoot, state, files);
      await ensureInstances(projectRoot, state, true);
    } catch (error) {
      if (error?.isPrerequisite) return { ...advisoryResult(error.message), fixes: [] };
      throw error;
    }
    const beforeResults = await state.lintInstance.lintFiles(files);
    const errorsBeforeByFile = new Map(beforeResults.map((result) => [result.filePath, countSeverity2(result.messages)]));
    const fixResults = await state.fixInstance.lintFiles(files);
    const fixes = [];
    const afterErrors = [];
    const afterWarnings = [];
    for (const result of fixResults) {
      const filePath = result.filePath;
      const original = readTextBounded(filePath, MAX_HASH_BYTES, io);
      const hasOutput = typeof result.output === "string" && original !== null && result.output !== original;
      if (!hasOutput) {
        const mapped = mapLintResults([result], maxWarnings);
        afterErrors.push(...mapped.errors);
        afterWarnings.push(...mapped.warnings);
        continue;
      }
      const errorsBefore = errorsBeforeByFile.get(filePath) ?? countSeverity2(result.messages);
      const typescript = await loadTypeScriptFor(state, projectRoot);
      const svelteParse = filePath.toLowerCase().endsWith(".svelte")
        ? await loadSvelteParseFor(state, projectRoot)
        : null;
      const validation = validateFixedSyntax(filePath, result.output, { typescript, svelteParse });
      const relintResults = await state.lintInstance.lintText(result.output, { filePath });
      const relintMessages = relintResults?.[0]?.messages ?? [];
      const errorsAfter = countSeverity2(relintMessages);
      const parseOk = validation === null ? !hasFatalMessage(relintMessages) : validation;
      const verified = parseOk && errorsAfter < errorsBefore;
      fixes.push({ path: filePath, fixedContent: result.output, errorsBefore, errorsAfter, verified });
      const mapped = mapLintResults(relintResults, maxWarnings);
      afterErrors.push(...mapped.errors);
      afterWarnings.push(...mapped.warnings);
    }
    return {
      errors: afterErrors,
      filesChecked: fixResults.length,
      prerequisiteAdvisory: null,
      warnings: afterWarnings.slice(0, maxWarnings),
      fixes,
    };
  }

  async function handle(method, params) {
    if (method === "ping") return { pong: true, pid: process.pid };
    if (method === "stats") {
      const memory = process.memoryUsage();
      return {
        rssBytes: memory.rss,
        heapUsedBytes: memory.heapUsed,
        projects: states.size,
        eslintInstances: [...states.entries()].reduce(
          (total, [, state]) => total + (state.lintInstance !== null ? 1 : 0) + (state.fixInstance !== null ? 1 : 0),
          0,
        ),
        recycleCount,
      };
    }
    if (method === "lint") return lint(params ?? {});
    if (method === "fix") return fix(params ?? {});
    const error = new Error(`unknown method: ${method}`);
    error.code = "UnknownMethod";
    throw error;
  }

  return { handle, states };
}

export function startServer(runner, input = process.stdin, output = process.stdout) {
  const rl = readline.createInterface({ input, crlfDelay: Infinity });
  let chain = Promise.resolve();
  rl.on("line", (line) => {
    if (!line.trim()) return;
    chain = chain.then(async () => {
      let request;
      try {
        request = JSON.parse(line);
      } catch {
        return;
      }
      const id = request.id ?? 0;
      try {
        const result = await runner.handle(request.method, request.params ?? {});
        output.write(`${JSON.stringify({ id, ok: true, result })}\n`);
      } catch (error) {
        output.write(`${JSON.stringify({
          id,
          ok: false,
          error: { code: error?.code ?? "InternalError", message: error?.message ?? String(error) },
        })}\n`);
      }
    });
  });
  return rl;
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
  startServer(createEslintRunner());
}

