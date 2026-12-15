// Warm Vitest runner for Fuse frontend sidecars.
// Speaks line-delimited JSON RPC over stdio (see contracts.md S13):
//   request  {"id":1,"method":"runAffected","params":{"projectRoot":"...","changedFiles":["..."],"maxFailures":5}}
//   response {"id":1,"ok":true,"result":{"passed":true,"passedCount":0,"failedCount":0,"skippedCount":0,"elapsedMs":0,"failures":[],"output":"","usedFallbackCli":false}}
// Methods: runAffected, runAll, ping, stats. A supervised createVitest
// instance runs with watch mode on but the Vite file watcher disabled and
// test isolation on. Changed files are invalidated by forward-slash module
// id, test specifications are globbed so new and deleted tests are picked
// up, affected specifications are rerun, and vi.mock reverse edges (test
// file to mocked module) select tests whose mock target changed.
// Browser-mode and Playwright projects go to the explicit CLI stage.
// Whenever alias resolution is uncertain (no module graph, or a changed
// file with alias configuration that never resolves in the graph) the
// runner falls back to "vitest run --related" so no affected test is
// missed. Every run writes a structured JSON report under the Fuse local
// state folder, never into the working tree.
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import * as readline from "node:readline";
import { createRequire } from "node:module";
import { pathToFileURL } from "node:url";

const CONFIG_BASE_NAMES = ["vitest.config", "vite.config"];
const CONFIG_EXTENSIONS = [".js", ".mjs", ".cjs", ".ts", ".mts", ".cts"];
const MAX_CONFIG_BYTES = 256 * 1024;
const MAX_REPORT_OUTPUT_CHARS = 8000;
const MAX_FAILURE_MESSAGE_CHARS = 300;
const DEFAULT_MAX_FAILURES = 50;
const DEFAULT_RUN_TIMEOUT_MS = 600000;
const DEFAULT_INITIAL_SETTLE_MS = 5000;
const CLI_RELATED_CHUNK_FILES = 100;
const CLI_MAX_CAPTURE_BYTES = 2 * 1024 * 1024;

export function normalizeVitestId(id) {
  return String(id).replace(/\\/g, "/");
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

// vi.mock("spec") and vi.mock('spec', ...) first-argument specifiers.
export function extractMockSpecifiers(text) {
  const specifiers = [];
  const seen = new Set();
  const pattern = /\bvi\.mock\(\s*["']([^"']+)["']/g;
  let match;
  while ((match = pattern.exec(String(text))) !== null) {
    if (!seen.has(match[1])) {
      seen.add(match[1]);
      specifiers.push(match[1]);
    }
  }
  return specifiers;
}

const MOCK_RESOLVE_EXTENSIONS = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte", ".json"];

// Resolves one vi.mock specifier to the forward-slash module id of its
// target file. Bare package specifiers stay as written; relative ones are
// joined onto the test file directory and probed on disk.
function existsAsFile(candidate, io = fs) {
  try {
    return io.statSync(candidate).isFile();
  } catch {
    return false;
  }
}

export function resolveMockTarget(testFileId, specifier, exists = (candidate) => existsAsFile(candidate)) {
  const testId = normalizeVitestId(testFileId);
  if (!specifier.startsWith(".")) return normalizeVitestId(specifier);
  const directory = testId.slice(0, testId.lastIndexOf("/"));
  const joined = path.posix.normalize(`${directory}/${specifier}`);
  const candidates = [joined];
  for (const ext of MOCK_RESOLVE_EXTENSIONS) candidates.push(joined + ext);
  if (joined.endsWith(".js")) candidates.push(`${joined.slice(0, -3)}.ts`, `${joined.slice(0, -3)}.tsx`, `${joined.slice(0, -3)}.mts`);
  if (joined.endsWith(".mjs")) candidates.push(`${joined.slice(0, -4)}.mts`);
  for (const ext of MOCK_RESOLVE_EXTENSIONS) candidates.push(`${joined}/index${ext}`);
  for (const candidate of candidates) {
    try {
      if (exists(candidate)) return normalizeVitestId(candidate);
    } catch {
      // A probing predicate that throws counts as "does not exist".
    }
  }
  return joined;
}

// Browser mode needs its own runner (Playwright or a real browser), so the
// warm instance must not drive it. Detected from config text and package
// dependencies, never from a Fuse setting.
export function detectBrowserMode(configText, packageJsonText = "") {
  const config = String(configText ?? "");
  if (/\bbrowser\s*:/.test(config)) return true;
  if (/provider\s*:\s*["']playwright["']/.test(config)) return true;
  if (/["']@vitest\/browser/.test(String(packageJsonText ?? "")) && /browser/.test(config)) return true;
  return false;
}

// Alias configuration exists when a Vite/Vitest config sets resolve.alias
// or a tsconfig sets compilerOptions.paths.
export function configUsesAliasOrPaths(configText, tsconfigText = "") {
  const config = String(configText ?? "");
  if (/resolve\s*:\s*\{[^}]*\balias\b/.test(config) || /\balias\s*:/.test(config)) return true;
  return /"paths"\s*:/.test(String(tsconfigText ?? ""));
}

// Warm selection is certain only when a module graph can prove which test
// files depend on the changed files. Without a graph, or with alias
// configuration and no changed file resolving in the graph, the CLI
// --related oracle decides instead.
export function isAliasResolutionUncertain({ moduleGraphAvailable, hasAliasOrPaths, changedFound, changedCount }) {
  if (!moduleGraphAvailable) return true;
  if (changedCount === 0) return false;
  if (hasAliasOrPaths && !changedFound) return true;
  return false;
}

// Counts pass, fail, and skip states over nested reporter task trees and
// collects concise failure lines. Suite tasks carry no result state and
// only contribute through their children.
export function collectReporterCounts(files, maxFailures = DEFAULT_MAX_FAILURES) {
  const counts = { passed: 0, failed: 0, skipped: 0, failures: [] };
  const limit = maxFailures > 0 ? maxFailures : DEFAULT_MAX_FAILURES;
  function visit(task, filePath) {
    if (!task || typeof task !== "object") return;
    const state = task.result?.state;
    if (state === "pass") {
      counts.passed += 1;
    } else if (state === "fail") {
      counts.failed += 1;
      if (counts.failures.length < limit) {
        const detail = task.result?.errors?.[0]?.message ?? task.name ?? "failed";
        const line = `${toForwardSlash(filePath)}: ${task.name ?? ""}: ${String(detail).replace(/\s+/g, " ").slice(0, MAX_FAILURE_MESSAGE_CHARS)}`;
        counts.failures.push(line.trim());
      }
    } else if (state === "skip" || state === "todo") {
      counts.skipped += 1;
    }
    for (const child of task.tasks ?? []) visit(child, filePath);
  }
  for (const file of files ?? []) {
    for (const task of file?.tasks ?? []) visit(task, file?.filepath ?? "");
  }
  return counts;
}

function toForwardSlash(value) {
  return String(value).split(path.sep).join("/").replace(/\\/g, "/");
}

// Invalidates one changed file in the warm instance by its forward-slash
// id, through vitest.invalidateFile when present and otherwise through
// the Vite module graph. Returns whether invalidation was delivered.
export async function invalidateVitestFile(vitest, moduleId) {
  const id = normalizeVitestId(moduleId);
  if (vitest && typeof vitest.invalidateFile === "function") {
    await vitest.invalidateFile(id);
    return true;
  }
  const graph = vitest?.server?.moduleGraph;
  const mod = typeof graph?.getModuleById === "function" ? graph.getModuleById(id) : null;
  if (mod && typeof graph.invalidateModule === "function") {
    graph.invalidateModule(mod);
    return true;
  }
  return false;
}

export function specificationFilePath(specification) {
  const raw = specification?.moduleId
    ?? specification?.file?.filepath
    ?? specification?.filepath
    ?? specification?.filePath
    ?? "";
  return normalizeVitestId(raw);
}

function defaultLocalStateReportsDir() {
  let base;
  if (process.platform === "win32") {
    base = process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local");
  } else if (process.platform === "darwin") {
    base = path.join(os.homedir(), "Library", "Application Support");
  } else {
    base = process.env.XDG_DATA_HOME || path.join(os.homedir(), ".local", "share");
  }
  return path.join(base, "fuse", "frontend-reports");
}

function stripAnsi(text) {
  return String(text).replace(/\x1b\[[0-9;]*m/g, "");
}

// Parses the JSON reporter document from captured CLI stdout. Vitest may
// print log lines around the document, so the outermost object span wins.
export function parseVitestJsonReport(stdout) {
  const text = stripAnsi(stdout ?? "");
  const candidates = [text.trim()];
  const first = text.indexOf("{");
  const last = text.lastIndexOf("}");
  if (first >= 0 && last > first) candidates.push(text.slice(first, last + 1));
  for (const candidate of candidates) {
    if (!candidate) continue;
    try {
      const parsed = JSON.parse(candidate);
      if (parsed && typeof parsed === "object" && ("numPassedTests" in parsed || "testResults" in parsed)) {
        return parsed;
      }
    } catch {
      // Try the next candidate span.
    }
  }
  return null;
}

export function countsFromVitestJsonReport(report, exitCode, maxFailures = DEFAULT_MAX_FAILURES) {
  const limit = maxFailures > 0 ? maxFailures : DEFAULT_MAX_FAILURES;
  if (!report) {
    return {
      passed: exitCode === 0,
      passedCount: 0,
      failedCount: exitCode === 0 ? 0 : 1,
      skippedCount: 0,
      failures: exitCode === 0 ? [] : ["vitest CLI failed without a JSON report"],
    };
  }
  const failures = [];
  for (const fileResult of report.testResults ?? []) {
    for (const assertion of fileResult?.assertionResults ?? []) {
      if (assertion?.status !== "failed" || failures.length >= limit) continue;
      const detail = (assertion.failureMessages ?? []).join(" ").replace(/\s+/g, " ").slice(0, MAX_FAILURE_MESSAGE_CHARS);
      failures.push(`${toForwardSlash(fileResult.name ?? "")}: ${assertion.fullName ?? assertion.title ?? ""}: ${detail}`.trim());
    }
  }
  const passedCount = report.numPassedTests ?? 0;
  const failedCount = report.numFailedTests ?? failures.length;
  const skippedCount = (report.numPendingTests ?? 0) + (report.numTodoTests ?? 0);
  return {
    passed: failedCount === 0 && exitCode === 0,
    passedCount,
    failedCount,
    skippedCount,
    failures,
  };
}

async function loadConsumerVitest(projectRoot) {
  const requireFromProject = createRequire(path.join(projectRoot, "package.json"));
  let resolved;
  try {
    resolved = requireFromProject.resolve("vitest/node");
  } catch {
    throw prerequisiteError(`vitest is not installed in '${projectRoot}'; run the package install before frontend test runs`);
  }
  const loaded = await import(pathToFileURL(resolved).href);
  const createVitest = loaded.createVitest ?? loaded.default?.createVitest ?? loaded.default;
  if (typeof createVitest !== "function") {
    throw prerequisiteError(`the vitest package in '${projectRoot}' does not export createVitest from 'vitest/node'`);
  }
  return { createVitest };
}

function findVitestCli(projectRoot, io) {
  const candidate = path.join(projectRoot, "node_modules", "vitest", "vitest.mjs");
  return io.existsSync(candidate) ? candidate : null;
}

function spawnCapture(file, args, options) {
  return new Promise((resolve, reject) => {
    const child = spawn(file, args, { cwd: options.cwd, windowsHide: true, env: options.env });
    let stdout = "";
    let stderr = "";
    let settled = false;
    const finish = (value) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      resolve(value);
    };
    const timer = setTimeout(() => {
      try { child.kill(); } catch { /* already gone */ }
    }, options.timeoutMs);
    child.on("error", (error) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      reject(error);
    });
    child.stdout.on("data", (chunk) => {
      stdout = (stdout + chunk.toString("utf8")).slice(-CLI_MAX_CAPTURE_BYTES);
    });
    child.stderr.on("data", (chunk) => {
      stderr = (stderr + chunk.toString("utf8")).slice(-CLI_MAX_CAPTURE_BYTES);
    });
    child.on("close", (code) => finish({ exitCode: code ?? 1, stdout, stderr }));
  });
}

async function defaultRunCli({ projectRoot, args, timeoutMs, io }) {
  const cliPath = findVitestCli(projectRoot, io);
  if (cliPath === null) {
    throw prerequisiteError(`vitest CLI was not found in '${projectRoot}'; run the package install before frontend test runs`);
  }
  const env = { ...process.env };
  delete env.NODE_OPTIONS;
  delete env.NODE_PATH;
  return spawnCapture(process.execPath, [cliPath, ...args], { cwd: projectRoot, timeoutMs, env });
}

export function createVitestRunner(deps = {}) {
  const loadVitest = deps.loadVitest ?? loadConsumerVitest;
  const runCli = deps.runCli ?? defaultRunCli;
  const io = deps.io ?? fs;
  const reportsDir = deps.reportsDir ?? null;
  const runTimeoutMs = deps.runTimeoutMs ?? DEFAULT_RUN_TIMEOUT_MS;
  const initialSettleMs = deps.initialSettleMs ?? DEFAULT_INITIAL_SETTLE_MS;
  const states = new Map();

  function stateFor(projectRoot) {
    let state = states.get(projectRoot);
    if (!state) {
      state = {
        vitest: null,
        pendingRun: null,
        initialFinished: null,
        knownSpecIds: new Set(),
        specFilePaths: new Map(),
        mockTargetsByTest: new Map(),
        mockTestsByTarget: new Map(),
      };
      states.set(projectRoot, state);
    }
    return state;
  }

  function refreshMockEdges(state, testFileId) {
    const normalizedTest = normalizeVitestId(testFileId);
    const previous = state.mockTargetsByTest.get(normalizedTest);
    if (previous) {
      for (const target of previous) {
        const tests = state.mockTestsByTarget.get(target);
        if (tests) {
          tests.delete(normalizedTest);
          if (tests.size === 0) state.mockTestsByTarget.delete(target);
        }
      }
      state.mockTargetsByTest.delete(normalizedTest);
    }
    const nativePath = process.platform === "win32" ? normalizedTest.replace(/\//g, path.sep) : normalizedTest;
    const text = readTextBounded(nativePath, MAX_CONFIG_BYTES, io);
    if (text === null) return;
    const targets = new Set();
    for (const specifier of extractMockSpecifiers(text)) {
      targets.add(resolveMockTarget(normalizedTest, specifier, (candidate) => existsAsFile(candidate, io)));
    }
    if (targets.size === 0) return;
    state.mockTargetsByTest.set(normalizedTest, targets);
    for (const target of targets) {
      let tests = state.mockTestsByTarget.get(target);
      if (!tests) {
        tests = new Set();
        state.mockTestsByTarget.set(target, tests);
      }
      tests.add(normalizedTest);
    }
  }

  function makeReporter(state, maxFailuresRef) {
    return {
      onInit() {},
      onCollected(files) {
        for (const file of files ?? []) {
          const filePath = normalizeVitestId(file?.filepath ?? "");
          if (filePath) {
            state.knownSpecIds.add(filePath);
            state.specFilePaths.set(filePath, filePath);
            refreshMockEdges(state, filePath);
          }
        }
      },
      onFinished(files) {
        if (state.initialFinished) {
          const resolveInitial = state.initialFinished;
          state.initialFinished = null;
          resolveInitial();
        }
        const pending = state.pendingRun;
        if (!pending) return;
        const finishedPaths = new Set((files ?? []).map((file) => normalizeVitestId(file?.filepath ?? "")));
        const complete = pending.expectAll || pending.paths.every((specPath) => finishedPaths.has(specPath));
        if (!complete && finishedPaths.size > 0) return;
        state.pendingRun = null;
        pending.resolve(collectReporterCounts(files, maxFailuresRef.value));
      },
    };
  }

  async function ensureVitest(projectRoot, state, maxFailuresRef) {
    if (state.vitest !== null) return state.vitest;
    const loaded = await loadVitest(projectRoot);
    const reporter = makeReporter(state, maxFailuresRef);
    const initialFinished = new Promise((resolve) => {
      state.initialFinished = resolve;
    });
    const vitest = await loaded.createVitest(
      "test",
      { watch: true, isolate: true, reporters: [reporter] },
      { server: { watch: null } },
    );
    state.vitest = vitest;
    if (initialSettleMs > 0) {
      let settleTimer = null;
      try {
        await Promise.race([
          initialFinished,
          new Promise((resolve) => { settleTimer = setTimeout(resolve, initialSettleMs); }),
        ]);
      } finally {
        clearTimeout(settleTimer);
        state.initialFinished = null;
      }
    }
    return vitest;
  }

  async function closeVitest(state) {
    const vitest = state.vitest;
    state.vitest = null;
    state.pendingRun = null;
    state.knownSpecIds.clear();
    state.specFilePaths.clear();
    if (vitest && typeof vitest.close === "function") {
      try {
        await vitest.close();
      } catch {
        // The instance is dropped either way; the next run recreates it.
      }
    }
  }

  function readProjectConfig(projectRoot) {
    const configTexts = [];
    for (const base of CONFIG_BASE_NAMES) {
      for (const ext of CONFIG_EXTENSIONS) {
        const text = readTextBounded(path.join(projectRoot, base + ext), MAX_CONFIG_BYTES, io);
        if (text !== null) configTexts.push(text);
      }
    }
    const packageJsonText = readTextBounded(path.join(projectRoot, "package.json"), MAX_CONFIG_BYTES, io) ?? "";
    let tsconfigText = "";
    try {
      for (const entry of io.readdirSync(projectRoot, { withFileTypes: true })) {
        if (entry.isFile() && /^tsconfig.*\.json$/.test(entry.name)) {
          tsconfigText += readTextBounded(path.join(projectRoot, entry.name), MAX_CONFIG_BYTES, io) ?? "";
        }
      }
    } catch {
      tsconfigText = "";
    }
    const joined = configTexts.join("\n");
    return {
      browser: detectBrowserMode(joined, packageJsonText),
      hasAliasOrPaths: configUsesAliasOrPaths(joined, tsconfigText),
    };
  }

  function moduleGraphOf(vitest) {
    return vitest?.server?.moduleGraph ?? null;
  }

  function dependentTestIds(vitest, changedIds) {
    const graph = moduleGraphOf(vitest);
    const reached = new Set();
    if (!graph || typeof graph.getModuleById !== "function") return reached;
    const visited = new Set();
    const queue = [...changedIds];
    while (queue.length > 0) {
      const id = normalizeVitestId(queue.shift());
      if (visited.has(id)) continue;
      visited.add(id);
      reached.add(id);
      let mod = null;
      try {
        mod = graph.getModuleById(id);
      } catch {
        mod = null;
      }
      for (const importer of mod?.importers ?? []) {
        const importerId = normalizeVitestId(importer?.id ?? importer?.url ?? "");
        if (importerId && !visited.has(importerId)) queue.push(importerId);
      }
    }
    return reached;
  }

  async function globSpecifications(vitest) {
    if (!vitest || typeof vitest.globTestSpecifications !== "function") return [];
    const specs = await vitest.globTestSpecifications();
    return Array.isArray(specs) ? specs : [];
  }

  // Invalidates changed files, globs specifications (new and deleted test
  // files included), and selects every specification with a reason to run:
  // itself changed, a dependency changed, its vi.mock target changed, or it
  // is new since the last glob.
  async function selectAffectedSpecifications(state, vitest, changedFiles) {
    const changedIds = changedFiles.map((file) => normalizeVitestId(file));
    for (const id of changedIds) {
      try {
        await invalidateVitestFile(vitest, id);
      } catch {
        // Invalidation is best effort; selection below still drives the run.
      }
    }
    const specs = await globSpecifications(vitest);
    const infos = specs.map((spec) => ({
      spec,
      moduleId: specificationFilePath(spec),
      filePath: specificationFilePath(spec),
    }));
    const previousKnown = new Set(state.knownSpecIds);
    const graph = moduleGraphOf(vitest);
    const graphAvailable = typeof graph?.getModuleById === "function" || typeof vitest?.invalidateFile === "function";
    const changedSet = new Set(changedIds);
    for (const id of changedIds) {
      if (/(?:\.test\.|\.spec\.)/.test(id)) refreshMockEdges(state, id);
    }
    const reached = dependentTestIds(vitest, changedIds);
    let changedFound = false;
    for (const id of changedIds) {
      if (reached.has(id) && graphAvailable && typeof graph?.getModuleById === "function") {
        let mod = null;
        try {
          mod = graph.getModuleById(id);
        } catch {
          mod = null;
        }
        if (mod) changedFound = true;
      }
      if (infos.some((info) => info.moduleId === id)) changedFound = true;
      if (state.mockTestsByTarget.has(id)) changedFound = true;
    }
    const selected = [];
    const currentKnown = new Set();
    for (const info of infos) {
      if (!info.moduleId) continue;
      currentKnown.add(info.moduleId);
      state.specFilePaths.set(info.moduleId, info.filePath);
      const isNew = !previousKnown.has(info.moduleId);
      if (isNew) refreshMockEdges(state, info.filePath);
      const mockHit = mockTestsHasChangedTarget(state, info.moduleId, changedSet);
      if (isNew || changedSet.has(info.moduleId) || reached.has(info.moduleId) || mockHit) {
        selected.push(info);
      }
    }
    let deletedCount = 0;
    for (const known of previousKnown) {
      if (!currentKnown.has(known)) {
        deletedCount += 1;
        state.specFilePaths.delete(known);
        state.mockTargetsByTest.delete(known);
      }
    }
    state.knownSpecIds = currentKnown;
    return { selected, allInfos: infos, graphAvailable, changedFound, deletedCount, changedIds };
  }

  function mockTestsHasChangedTarget(state, testId, changedSet) {
    const targets = state.mockTargetsByTest.get(testId);
    if (!targets) return false;
    return [...targets].some((target) => changedSet.has(target));
  }

  async function executeSpecifications(state, vitest, infos, expectAll, maxFailures, timeoutMs) {
    const startedAt = Date.now();
    const paths = infos.map((info) => info.filePath || info.moduleId);
    let timer = null;
    const finished = new Promise((resolve) => {
      state.pendingRun = { paths, expectAll, resolve };
    });
    const timedOut = new Promise((resolve) => {
      timer = setTimeout(() => resolve("timeout"), timeoutMs);
    });
    try {
      const specs = infos.map((info) => info.spec);
      if (typeof vitest.rerunTestSpecifications === "function") {
        await vitest.rerunTestSpecifications(specs);
      } else if (typeof vitest.runTestSpecifications === "function") {
        await vitest.runTestSpecifications(specs);
      } else {
        throw new Error("the vitest instance exposes neither rerunTestSpecifications nor runTestSpecifications");
      }
    } catch (error) {
      clearTimeout(timer);
      state.pendingRun = null;
      throw error;
    }
    const winner = await Promise.race([finished, timedOut]);
    clearTimeout(timer);
    if (winner === "timeout") {
      await closeVitest(state);
      return {
        passed: false,
        passedCount: 0,
        failedCount: 1,
        skippedCount: 0,
        failures: [`vitest run timed out after ${timeoutMs} ms`],
        output: `vitest run timed out after ${timeoutMs} ms`,
        usedFallbackCli: false,
        elapsedMs: Date.now() - startedAt,
        timedOut: true,
      };
    }
    const counts = winner;
    return {
      passed: counts.failed === 0,
      passedCount: counts.passed,
      failedCount: counts.failed,
      skippedCount: counts.skipped,
      failures: counts.failures,
      output: `${counts.passed} passed, ${counts.failed} failed, ${counts.skipped} skipped (${infos.length} specifications)`.slice(0, MAX_REPORT_OUTPUT_CHARS),
      usedFallbackCli: false,
      elapsedMs: Date.now() - startedAt,
      timedOut: false,
    };
  }

  async function runCliMode(projectRoot, mode, files, maxFailures, timeoutMs) {
    const startedAt = Date.now();
    const chunks = mode === "related"
      ? chunkList(files, CLI_RELATED_CHUNK_FILES)
      : [null];
    const merged = { passed: true, passedCount: 0, failedCount: 0, skippedCount: 0, failures: [], outputs: [] };
    for (const chunk of chunks) {
      const args = ["run"];
      if (mode === "related") args.push("--related", ...chunk);
      args.push("--reporter=json");
      const captured = await runCli({ projectRoot, args, timeoutMs, io });
      const report = parseVitestJsonReport(captured.stdout ?? "");
      const counts = countsFromVitestJsonReport(report, captured.exitCode ?? 1, maxFailures);
      merged.passed = merged.passed && counts.passed;
      merged.passedCount += counts.passedCount;
      merged.failedCount += counts.failedCount;
      merged.skippedCount += counts.skippedCount;
      merged.failures.push(...counts.failures);
      const tail = stripAnsi(`${captured.stdout ?? ""}\n${captured.stderr ?? ""}`).trim().slice(-MAX_REPORT_OUTPUT_CHARS);
      if (tail) merged.outputs.push(tail);
    }
    return {
      passed: merged.passed,
      passedCount: merged.passedCount,
      failedCount: merged.failedCount,
      skippedCount: merged.skippedCount,
      failures: merged.failures.slice(0, maxFailures > 0 ? maxFailures : DEFAULT_MAX_FAILURES),
      output: merged.outputs.join("\n").slice(0, MAX_REPORT_OUTPUT_CHARS),
      usedFallbackCli: true,
      elapsedMs: Date.now() - startedAt,
    };
  }

  function chunkList(values, size) {
    const chunks = [];
    for (let index = 0; index < values.length; index += size) {
      chunks.push(values.slice(index, index + size));
    }
    return chunks.length > 0 ? chunks : [[]];
  }

  function writeReport(projectRoot, method, result, detail) {
    try {
      const directory = deps.reportsDir ?? defaultLocalStateReportsDir();
      io.mkdirSync(directory, { recursive: true });
      const stamp = new Date().toISOString().replace(/[:.]/g, "-");
      const name = `${hashContent(toForwardSlash(path.resolve(projectRoot))).slice(0, 16)}-${stamp}-vitest.json`;
      const reportPath = path.join(directory, name);
      const body = {
        projectRoot: toForwardSlash(path.resolve(projectRoot)),
        method,
        at: new Date().toISOString(),
        passed: result.passed,
        passedCount: result.passedCount,
        failedCount: result.failedCount,
        skippedCount: result.skippedCount,
        elapsedMs: result.elapsedMs,
        failures: result.failures,
        usedFallbackCli: result.usedFallbackCli,
        ...detail,
      };
      io.writeFileSync(reportPath, `${JSON.stringify(body, null, 2)}\n`, "utf8");
      return reportPath;
    } catch {
      return null;
    }
  }

  function failureResult(message, usedFallbackCli) {
    return {
      passed: false,
      passedCount: 0,
      failedCount: 1,
      skippedCount: 0,
      failures: [message],
      output: message.slice(0, MAX_REPORT_OUTPUT_CHARS),
      usedFallbackCli,
      elapsedMs: 0,
    };
  }

  function checkedParams(params) {
    const projectRoot = params?.projectRoot;
    if (typeof projectRoot !== "string" || projectRoot.length === 0) {
      throw invalidParamsError("vitest runner requires params.projectRoot");
    }
    const changedFiles = Array.isArray(params?.changedFiles)
      ? params.changedFiles.filter((file) => typeof file === "string" && file.length > 0)
      : [];
    const maxFailures = Number.isFinite(params?.maxFailures) && params.maxFailures > 0
      ? Math.trunc(params.maxFailures)
      : DEFAULT_MAX_FAILURES;
    const timeoutMs = Number.isFinite(params?.timeoutMs) && params.timeoutMs > 0
      ? Math.trunc(params.timeoutMs)
      : runTimeoutMs;
    return { projectRoot, changedFiles, maxFailures, timeoutMs };
  }

  function publicResult(result) {
    return {
      passed: result.passed,
      passedCount: result.passedCount,
      failedCount: result.failedCount,
      skippedCount: result.skippedCount,
      elapsedMs: result.elapsedMs,
      failures: result.failures,
      output: result.output,
      usedFallbackCli: result.usedFallbackCli,
    };
  }

  async function runAffected(params) {
    const { projectRoot, changedFiles, maxFailures, timeoutMs } = checkedParams(params);
    const state = stateFor(projectRoot);
    const config = readProjectConfig(projectRoot);
    const maxFailuresRef = { value: maxFailures };
    if (config.browser) {
      try {
        const cliResult = await runCliMode(projectRoot, "browser", changedFiles, maxFailures, timeoutMs);
        cliResult.reportPath = writeReport(projectRoot, "runAffected", cliResult, { mode: "browser-cli" }) ?? undefined;
        return { ...publicResult(cliResult), ...(cliResult.reportPath ? { reportPath: cliResult.reportPath } : {}) };
      } catch (error) {
        const failed = failureResult(`browser-mode vitest CLI stage failed: ${error?.message ?? String(error)}`, true);
        writeReport(projectRoot, "runAffected", failed, { mode: "browser-cli" });
        return publicResult(failed);
      }
    }
    let warmResult = null;
    let warmError = null;
    try {
      const vitest = await ensureVitest(projectRoot, state, maxFailuresRef);
      const selection = await selectAffectedSpecifications(state, vitest, changedFiles);
      const uncertain = isAliasResolutionUncertain({
        moduleGraphAvailable: selection.graphAvailable,
        hasAliasOrPaths: config.hasAliasOrPaths,
        changedFound: selection.changedFound,
        changedCount: changedFiles.length,
      });
      if (uncertain) {
        const cliResult = await runCliMode(projectRoot, "related", changedFiles, maxFailures, timeoutMs);
        cliResult.reportPath = writeReport(projectRoot, "runAffected", cliResult, {
          mode: "related-cli",
          reason: "alias resolution uncertain",
          specifications: selection.selected.length,
        }) ?? undefined;
        return { ...publicResult(cliResult), ...(cliResult.reportPath ? { reportPath: cliResult.reportPath } : {}) };
      }
      if (selection.selected.length === 0) {
        warmResult = {
          passed: true,
          passedCount: 0,
          failedCount: 0,
          skippedCount: 0,
          failures: [],
          output: "no affected test specifications",
          usedFallbackCli: false,
          elapsedMs: 0,
        };
      } else {
        warmResult = await executeSpecifications(state, vitest, selection.selected, false, maxFailures, timeoutMs);
      }
      warmResult.reportPath = writeReport(projectRoot, "runAffected", warmResult, {
        mode: "warm",
        specifications: selection.selected.length,
        knownSpecifications: selection.allInfos.length,
        deletedSpecifications: selection.deletedCount,
      }) ?? undefined;
      return { ...publicResult(warmResult), ...(warmResult.reportPath ? { reportPath: warmResult.reportPath } : {}) };
    } catch (error) {
      warmError = error;
    }
    try {
      const cliResult = await runCliMode(projectRoot, "related", changedFiles, maxFailures, timeoutMs);
      cliResult.reportPath = writeReport(projectRoot, "runAffected", cliResult, {
        mode: "related-cli",
        reason: warmError?.message ?? "warm vitest unavailable",
      }) ?? undefined;
      return { ...publicResult(cliResult), ...(cliResult.reportPath ? { reportPath: cliResult.reportPath } : {}) };
    } catch {
      const message = warmError?.isPrerequisite
        ? warmError.message
        : `warm vitest failed and the CLI fallback is unavailable: ${warmError?.message ?? String(warmError)}`;
      const failed = failureResult(message, false);
      writeReport(projectRoot, "runAffected", failed, { mode: "unavailable" });
      return publicResult(failed);
    }
  }

  async function runAll(params) {
    const { projectRoot, maxFailures, timeoutMs } = checkedParams({ ...params, changedFiles: [] });
    const state = stateFor(projectRoot);
    const config = readProjectConfig(projectRoot);
    const maxFailuresRef = { value: maxFailures };
    if (config.browser) {
      try {
        const cliResult = await runCliMode(projectRoot, "browser", [], maxFailures, timeoutMs);
        cliResult.reportPath = writeReport(projectRoot, "runAll", cliResult, { mode: "browser-cli" }) ?? undefined;
        return { ...publicResult(cliResult), ...(cliResult.reportPath ? { reportPath: cliResult.reportPath } : {}) };
      } catch (error) {
        const failed = failureResult(`browser-mode vitest CLI stage failed: ${error?.message ?? String(error)}`, true);
        writeReport(projectRoot, "runAll", failed, { mode: "browser-cli" });
        return publicResult(failed);
      }
    }
    try {
      const vitest = await ensureVitest(projectRoot, state, maxFailuresRef);
      const specs = await globSpecifications(vitest);
      const infos = specs.map((spec) => ({
        spec,
        moduleId: specificationFilePath(spec),
        filePath: specificationFilePath(spec),
      })).filter((info) => info.moduleId);
      state.knownSpecIds = new Set(infos.map((info) => info.moduleId));
      for (const info of infos) state.specFilePaths.set(info.moduleId, info.filePath);
      if (infos.length === 0) {
        const empty = {
          passed: true,
          passedCount: 0,
          failedCount: 0,
          skippedCount: 0,
          failures: [],
          output: "no test specifications found",
          usedFallbackCli: false,
          elapsedMs: 0,
        };
        empty.reportPath = writeReport(projectRoot, "runAll", empty, { mode: "warm", specifications: 0 }) ?? undefined;
        return { ...publicResult(empty), ...(empty.reportPath ? { reportPath: empty.reportPath } : {}) };
      }
      const warmResult = await executeSpecifications(state, vitest, infos, true, maxFailures, timeoutMs);
      warmResult.reportPath = writeReport(projectRoot, "runAll", warmResult, {
        mode: "warm",
        specifications: infos.length,
      }) ?? undefined;
      return { ...publicResult(warmResult), ...(warmResult.reportPath ? { reportPath: warmResult.reportPath } : {}) };
    } catch (warmError) {
      try {
        const cliResult = await runCliMode(projectRoot, "all", [], maxFailures, timeoutMs);
        cliResult.reportPath = writeReport(projectRoot, "runAll", cliResult, {
          mode: "cli",
          reason: warmError?.message ?? "warm vitest unavailable",
        }) ?? undefined;
        return { ...publicResult(cliResult), ...(cliResult.reportPath ? { reportPath: cliResult.reportPath } : {}) };
      } catch {
        const message = warmError?.isPrerequisite
          ? warmError.message
          : `warm vitest failed and the CLI fallback is unavailable: ${warmError?.message ?? String(warmError)}`;
        const failed = failureResult(message, false);
        writeReport(projectRoot, "runAll", failed, { mode: "unavailable" });
        return publicResult(failed);
      }
    }
  }

  async function handle(method, params) {
    if (method === "ping") return { pong: true, pid: process.pid };
    if (method === "stats") {
      const memory = process.memoryUsage();
      let knownSpecs = 0;
      let mockTargets = 0;
      let liveInstances = 0;
      for (const state of states.values()) {
        knownSpecs += state.knownSpecIds.size;
        mockTargets += state.mockTestsByTarget.size;
        if (state.vitest !== null) liveInstances += 1;
      }
      return {
        rssBytes: memory.rss,
        heapUsedBytes: memory.heapUsed,
        projects: states.size,
        liveInstances,
        knownSpecifications: knownSpecs,
        mockTargets,
      };
    }
    if (method === "runAffected") return runAffected(params ?? {});
    if (method === "runAll") return runAll(params ?? {});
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
  rl.on("close", () => {
    chain.then(async () => {
      for (const state of runner.states?.values?.() ?? []) {
        const vitest = state.vitest;
        state.vitest = null;
        if (vitest && typeof vitest.close === "function") {
          try {
            await vitest.close();
          } catch {
            // Process exit follows regardless.
          }
        }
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
  startServer(createVitestRunner());
}

