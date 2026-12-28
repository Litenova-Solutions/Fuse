// Offline tests for the warm ESLint and Vitest sidecar runners. Fakes stand
// in for the consumer eslint and vitest packages so the suite needs no
// install; temp directories hold the real config and source files the
// runners hash, scan, and propose fixes for. Run with:
//   node --test tests/Fuse.Tests/Frontend/Workers/runners.test.mjs
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import {
  collectDependencyFiles,
  computeConfigHash,
  countSeverity2,
  createEslintRunner,
  extractRelativeSpecifiers,
  findConfigInputFiles,
  hasFatalMessage,
  mapLintResults,
  resolveRelativeFile,
  validateFixedSyntax,
} from "../../../../src/Fuse.Frontend/Languages/Frontend/Workers/eslint-runner.mjs";
import {
  collectReporterCounts,
  configUsesAliasOrPaths,
  countsFromVitestJsonReport,
  createVitestRunner,
  detectBrowserMode,
  extractMockSpecifiers,
  invalidateVitestFile,
  isAliasResolutionUncertain,
  normalizeVitestId,
  parseVitestJsonReport,
  resolveMockTarget,
} from "../../../../src/Fuse.Frontend/Languages/Frontend/Workers/vitest-runner.mjs";

const workersDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../../../../src/Fuse.Frontend/Languages/Frontend/Workers");

function tempDir(t) {
  const directory = fs.realpathSync(fs.mkdtempSync(path.join(os.tmpdir(), "fuse-runner-test-")));
  t.after(() => fs.rmSync(directory, { recursive: true, force: true }));
  return directory;
}

function write(root, relative, content) {
  const target = path.join(root, relative);
  fs.mkdirSync(path.dirname(target), { recursive: true });
  fs.writeFileSync(target, content, "utf8");
  return target;
}

const fakeTypeScript = {
  ScriptTarget: { Latest: 99 },
  ScriptKind: { TS: 0, TSX: 1, JS: 2 },
  createSourceFile(_name, text) {
    return { parseDiagnostics: text.includes("SYNTAX_ERROR") ? [{ message: "parse failed" }] : [] };
  },
};

function makeFakeEslintClass(behaviour) {
  const instances = [];
  class FakeESLint {
    constructor(options) {
      this.options = options;
      instances.push(this);
    }
    async lintFiles(files) {
      return behaviour.lintFiles(files, this.options);
    }
    async lintText(text, options) {
      return [{ filePath: options.filePath, messages: behaviour.lintTextMessages(text, options.filePath) }];
    }
  }
  FakeESLint.instances = instances;
  return FakeESLint;
}

function fakeEslintRunner(behaviour, extraDeps = {}) {
  const FakeESLint = makeFakeEslintClass(behaviour);
  const runner = createEslintRunner({
    loadEslint: async () => ({ ESLint: FakeESLint, version: behaviour.version ?? "9.39.0" }),
    loadTypeScript: async () => fakeTypeScript,
    loadSvelteCompiler: async () => behaviour.svelteParse ?? null,
    ...extraDeps,
  });
  return { runner, FakeESLint };
}

test("eslint pure helpers map severity and extract relative specifiers", () => {
  const mapped = mapLintResults([
    {
      filePath: "/p/a.ts",
      messages: [
        { severity: 2, ruleId: "no-unused-vars", line: 3, column: 5, message: "unused" },
        { severity: 1, ruleId: "eqeqeq", line: 4, column: 1, message: "warning one" },
        { severity: 2, ruleId: null, line: 1, column: 1, message: "Parsing error badly", fatal: true },
        { severity: 1, ruleId: null, line: 9, column: 2, message: "warning two" },
      ],
    },
  ], 1);
  assert.equal(mapped.errors.length, 2);
  assert.deepEqual(mapped.errors[0], {
    path: "/p/a.ts", line: 3, column: 5, id: "no-unused-vars", message: "unused", fromAnalyzer: true,
  });
  assert.equal(mapped.errors[1].id, "eslint/fatal");
  assert.equal(mapped.warnings.length, 1);
  assert.match(mapped.warnings[0], /warning one/);
  assert.equal(countSeverity2([{ severity: 2 }, { severity: 1 }, { severity: 2 }]), 2);
  assert.equal(hasFatalMessage([{ severity: 2, ruleId: "x" }]), false);
  assert.equal(hasFatalMessage([{ severity: 2, ruleId: null }]), true);
  assert.deepEqual(
    extractRelativeSpecifiers("import { a } from './a';\nimport './b';\nconst c = require('../c');\nexport * from './d';\nimport('pkg');"),
    ["./a", "./b", "../c", "./d"],
  );
});

test("eslint path resolution probes extensions and ts paths, and the dependency closure", (t) => {
  const root = tempDir(t);
  const bFile = write(root, "src/b.ts", "export const b = 1;\n");
  write(root, "src/a.ts", "import { b } from './b.js';\nimport { c } from './c';\n");
  write(root, "src/c/index.ts", "export const c = 1;\n");
  const aFile = path.join(root, "src/a.ts");
  assert.equal(resolveRelativeFile(aFile, "./b.js"), bFile);
  assert.equal(resolveRelativeFile(aFile, "./missing"), null);
  const closure = collectDependencyFiles([aFile]);
  assert.deepEqual(
    closure.map((file) => path.relative(root, file).split(path.sep).join("/")),
    ["src/a.ts", "src/b.ts", "src/c/index.ts"],
  );
});

test("eslint config hash covers config, local plugin, package, and tsconfig files", (t) => {
  const root = tempDir(t);
  write(root, "eslint.config.mjs", "import plugin from './local-rule.mjs';\nexport default [plugin];\n");
  write(root, "local-rule.mjs", "export default {};\n");
  write(root, "package.json", "{\"name\":\"fixture\"}\n");
  write(root, "tsconfig.json", "{\"compilerOptions\":{}}\n");
  const inputs = findConfigInputFiles(root).map((file) => path.relative(root, file).split(path.sep).join("/"));
  assert.deepEqual(inputs, ["eslint.config.mjs", "local-rule.mjs", "package.json", "tsconfig.json"]);
  const before = computeConfigHash(root);
  write(root, "local-rule.mjs", "export default { changed: true };\n");
  assert.notEqual(computeConfigHash(root), before);
  const afterPlugin = computeConfigHash(root);
  write(root, "tsconfig.json", "{\"compilerOptions\":{\"strict\":true}}\n");
  assert.notEqual(computeConfigHash(root), afterPlugin);
});

test("eslint syntax validation defers unknown kinds and parses ts and svelte", () => {
  assert.equal(validateFixedSyntax("a.ts", "ok", { typescript: fakeTypeScript }), true);
  assert.equal(validateFixedSyntax("a.ts", "SYNTAX_ERROR", { typescript: fakeTypeScript }), false);
  assert.equal(validateFixedSyntax("a.ts", "ok", { typescript: null }), false);
  const parse = (text) => { if (text.includes("BROKEN")) throw new Error("bad svelte"); };
  assert.equal(validateFixedSyntax("C.svelte", "fine", { svelteParse: parse }), true);
  assert.equal(validateFixedSyntax("C.svelte", "BROKEN", { svelteParse: parse }), false);
  assert.equal(validateFixedSyntax("C.svelte", "fine", { svelteParse: null }), false);
  assert.equal(validateFixedSyntax("a.vue", "anything", {}), null);
});

test("eslint lint maps errors, passes content cache options outside the tree, and reuses the instance", async (t) => {
  const root = tempDir(t);
  const aFile = write(root, "src/a.ts", "export const a = 1;\n");
  write(root, "eslint.config.mjs", "export default [];\n");
  const behaviour = {
    lintFiles: async (files, options) => files.map((filePath) => ({
      filePath,
      messages: options.fix ? [] : [
        { severity: 2, ruleId: "no-unused-vars", line: 1, column: 14, message: "'a' is defined but never used" },
        { severity: 1, ruleId: "prefer-const", line: 1, column: 1, message: "prefer const" },
      ],
    })),
    lintTextMessages: () => [],
  };
  const { runner, FakeESLint } = fakeEslintRunner(behaviour);
  const result = await runner.handle("lint", { projectRoot: root, files: [aFile] });
  assert.equal(result.filesChecked, 1);
  assert.equal(result.prerequisiteAdvisory, null);
  assert.equal(result.errors.length, 1);
  assert.equal(result.errors[0].id, "no-unused-vars");
  assert.equal(result.errors[0].fromAnalyzer, true);
  assert.equal(result.warnings.length, 1);
  assert.equal(FakeESLint.instances.length, 1);
  const options = FakeESLint.instances[0].options;
  assert.equal(options.cache, true);
  assert.equal(options.cacheStrategy, "content");
  assert.equal(options.cwd, root);
  assert.equal(options.fix, false);
  assert.ok(!options.cacheLocation.startsWith(root), "cache stays outside the working tree");
  await runner.handle("lint", { projectRoot: root, files: [aFile] });
  assert.equal(FakeESLint.instances.length, 1, "unchanged inputs reuse the warm instance");
});

test("eslint lint reports advisories for a missing package and for ESLint 8", async (t) => {
  const root = tempDir(t);
  const aFile = write(root, "src/a.ts", "export const a = 1;\n");
  const missing = createEslintRunner({
    loadEslint: async () => { const error = new Error("eslint is not installed; run the package install"); error.isPrerequisite = true; throw error; },
  });
  const missingResult = await missing.handle("lint", { projectRoot: root, files: [aFile] });
  assert.equal(missingResult.filesChecked, 0);
  assert.match(missingResult.prerequisiteAdvisory, /not installed/);

  const old = fakeEslintRunner({
    version: "8.57.0",
    lintFiles: async () => [],
    lintTextMessages: () => [],
  }).runner;
  const oldResult = await old.handle("lint", { projectRoot: root, files: [aFile] });
  assert.match(oldResult.prerequisiteAdvisory, /v9 or v10/);
  assert.equal(oldResult.filesChecked, 0);
});

test("eslint instance recycles on config change and on imported dependency change", async (t) => {
  const root = tempDir(t);
  const aFile = write(root, "src/a.ts", "import { b } from './b';\nexport const a = b;\n");
  write(root, "src/b.ts", "export const b = 1;\n");
  write(root, "eslint.config.mjs", "export default [];\n");
  const { runner, FakeESLint } = fakeEslintRunner({
    lintFiles: async (files) => files.map((filePath) => ({ filePath, messages: [] })),
    lintTextMessages: () => [],
  });
  await runner.handle("lint", { projectRoot: root, files: [aFile] });
  assert.equal(FakeESLint.instances.length, 1);
  write(root, "src/b.ts", "export const b = 2;\n");
  await runner.handle("lint", { projectRoot: root, files: [aFile] });
  assert.equal(FakeESLint.instances.length, 2, "typed linting refreshes when a dependency source changes");
  write(root, "eslint.config.mjs", "export default [{ rules: {} }];\n");
  await runner.handle("lint", { projectRoot: root, files: [aFile] });
  assert.equal(FakeESLint.instances.length, 3, "config change recycles the instance");
  const stats = await runner.handle("stats", {});
  assert.equal(stats.projects, 1);
  assert.ok(stats.recycleCount >= 2);
});

test("eslint fix verifies by parse and strict decrease without writing the tree", async (t) => {
  const root = tempDir(t);
  const original = "var a = 1;\n";
  const aFile = write(root, "src/a.ts", original);
  const fixed = "const a = 1;\n";
  const { runner } = fakeEslintRunner({
    lintFiles: async (files, options) => files.map((filePath) => (options.fix
      ? { filePath, messages: [], output: fixed }
      : { filePath, messages: [{ severity: 2, ruleId: "prefer-const", line: 1, column: 1, message: "prefer const" }] })),
    lintTextMessages: () => [],
  });
  const result = await runner.handle("fix", { projectRoot: root, files: [aFile] });
  assert.equal(result.fixes.length, 1);
  assert.deepEqual(
    { path: result.fixes[0].path, fixedContent: result.fixes[0].fixedContent, before: result.fixes[0].errorsBefore, after: result.fixes[0].errorsAfter, verified: result.fixes[0].verified },
    { path: aFile, fixedContent: fixed, before: 1, after: 0, verified: true },
  );
  assert.equal(result.errors.length, 0);
  assert.equal(fs.readFileSync(aFile, "utf8"), original, "fix proposals never write the working tree");
});

test("eslint fix refuses verification on parse failure and on no strict decrease", async (t) => {
  const root = tempDir(t);
  const aFile = write(root, "src/a.ts", "var a = 1;\n");
  const brokenFixed = "SYNTAX_ERROR fixed\n";
  const broken = fakeEslintRunner({
    lintFiles: async (files, options) => files.map((filePath) => (options.fix
      ? { filePath, messages: [], output: brokenFixed }
      : { filePath, messages: [{ severity: 2, ruleId: "prefer-const", line: 1, column: 1, message: "prefer const" }] })),
    lintTextMessages: () => [],
  }).runner;
  const brokenResult = await broken.handle("fix", { projectRoot: root, files: [aFile] });
  assert.equal(brokenResult.fixes[0].verified, false, "parse diagnostics refuse the fix");

  const stillBroken = fakeEslintRunner({
    lintFiles: async (files, options) => files.map((filePath) => (options.fix
      ? { filePath, messages: [], output: "const a = 2;\n" }
      : { filePath, messages: [{ severity: 2, ruleId: "prefer-const", line: 1, column: 1, message: "prefer const" }] })),
    lintTextMessages: () => [{ severity: 2, ruleId: "no-other", line: 1, column: 1, message: "still wrong" }],
  }).runner;
  const stillResult = await stillBroken.handle("fix", { projectRoot: root, files: [aFile] });
  assert.equal(stillResult.fixes[0].verified, false, "no strict decrease refuses the fix");
  assert.equal(stillResult.errors.length, 1);
  assert.equal(stillResult.errors[0].id, "no-other");
});

test("eslint fix validates svelte output with the consumer svelte parser", async (t) => {
  const root = tempDir(t);
  const svelteFile = write(root, "src/C.svelte", "<script>var a = 1;</script>\n");
  const parse = (text) => { if (text.includes("BROKEN")) throw new Error("bad svelte"); };
  const { runner } = fakeEslintRunner({
    svelteParse: parse,
    lintFiles: async (files, options) => files.map((filePath) => (options.fix
      ? { filePath, messages: [], output: "<script>BROKEN</script>\n" }
      : { filePath, messages: [{ severity: 2, ruleId: "svelte/rule", line: 1, column: 1, message: "fix me" }] })),
    lintTextMessages: () => [],
  });
  const result = await runner.handle("fix", { projectRoot: root, files: [svelteFile] });
  assert.equal(result.fixes[0].verified, false);
});

test("eslint runner handles ping, stats, unknown methods, and invalid params", async (t) => {
  const root = tempDir(t);
  const { runner } = fakeEslintRunner({ lintFiles: async () => [], lintTextMessages: () => [] });
  assert.deepEqual(await runner.handle("ping", {}), { pong: true, pid: process.pid });
  const stats = await runner.handle("stats", {});
  assert.equal(typeof stats.rssBytes, "number");
  assert.equal(stats.projects, 0);
  await assert.rejects(() => runner.handle("nope", {}), (error) => error.code === "UnknownMethod");
  await assert.rejects(() => runner.handle("lint", {}), (error) => error.code === "InvalidParams");
  assert.deepEqual(
    await runner.handle("lint", { projectRoot: root, files: [] }),
    { errors: [], filesChecked: 0, prerequisiteAdvisory: null, warnings: [] },
  );
});

test("vitest pure helpers normalize ids, extract mocks, and judge uncertainty", () => {
  assert.equal(normalizeVitestId("C:\\proj\\src\\a.ts"), "C:/proj/src/a.ts");
  assert.deepEqual(
    extractMockSpecifiers("vi.mock('./dep');\nvi.mock(\"../x\", () => ({}));\nvi.mock('./dep');\nother.mock('./no');"),
    ["./dep", "../x"],
  );
  assert.equal(resolveMockTarget("/p/test/a.test.ts", "pkg"), "pkg");
  assert.equal(
    resolveMockTarget("/p/test/a.test.ts", "../src/dep", (candidate) => candidate === "/p/src/dep.ts"),
    "/p/src/dep.ts",
  );
  assert.equal(detectBrowserMode("export default { test: { browser: { enabled: true } } }"), true);
  assert.equal(detectBrowserMode("export default { test: { browser: { provider: 'playwright' } } }"), true);
  assert.equal(detectBrowserMode("export default { test: {} }"), false);
  assert.equal(configUsesAliasOrPaths("export default { resolve: { alias: { '@': '/src' } } }"), true);
  assert.equal(configUsesAliasOrPaths("export default {}", "{\"compilerOptions\":{\"paths\":{\"@/*\":[\"./src/*\"]}}}"), true);
  assert.equal(configUsesAliasOrPaths("export default {}", "{}"), false);
  assert.equal(isAliasResolutionUncertain({ moduleGraphAvailable: false, hasAliasOrPaths: false, changedFound: true, changedCount: 1 }), true);
  assert.equal(isAliasResolutionUncertain({ moduleGraphAvailable: true, hasAliasOrPaths: true, changedFound: false, changedCount: 1 }), true);
  assert.equal(isAliasResolutionUncertain({ moduleGraphAvailable: true, hasAliasOrPaths: true, changedFound: true, changedCount: 1 }), false);
  assert.equal(isAliasResolutionUncertain({ moduleGraphAvailable: true, hasAliasOrPaths: false, changedFound: false, changedCount: 0 }), false);
});

test("vitest reporter counts nest suites and the JSON report parser maps counts", () => {
  const counts = collectReporterCounts([
    {
      filepath: "/p/a.test.ts",
      tasks: [
        { name: "one", result: { state: "pass" } },
        {
          name: "suite",
          tasks: [
            { name: "two", result: { state: "fail", errors: [{ message: "boom happened" }] } },
            { name: "three", result: { state: "skip" } },
            { name: "four", result: { state: "todo" } },
          ],
        },
      ],
    },
  ]);
  assert.deepEqual(
    { passed: counts.passed, failed: counts.failed, skipped: counts.skipped },
    { passed: 1, failed: 1, skipped: 2 },
  );
  assert.match(counts.failures[0], /a\.test\.ts: two: boom happened/);

  const report = parseVitestJsonReport(`log line\n${JSON.stringify({
    numPassedTests: 2, numFailedTests: 1, numPendingTests: 1, numTodoTests: 0,
    testResults: [{
      name: "/p/a.test.ts",
      assertionResults: [
        { status: "passed", fullName: "ok" },
        { status: "failed", fullName: "bad", failureMessages: ["expected 1 got 2"] },
      ],
    }],
  })}\ntrailing`);
  const mapped = countsFromVitestJsonReport(report, 1);
  assert.equal(mapped.passed, false);
  assert.equal(mapped.passedCount, 2);
  assert.equal(mapped.failedCount, 1);
  assert.equal(mapped.skippedCount, 1);
  assert.match(mapped.failures[0], /bad: expected 1 got 2/);
  assert.equal(parseVitestJsonReport("no json here"), null);
  assert.equal(countsFromVitestJsonReport(null, 0).passed, true);
  assert.equal(countsFromVitestJsonReport(null, 2).passed, false);
});

test("vitest invalidation uses invalidateFile or falls back to the module graph", async () => {
  const calls = [];
  assert.equal(await invalidateVitestFile({ invalidateFile: async (id) => calls.push(id) }, "C:\\p\\a.ts"), true);
  assert.deepEqual(calls, ["C:/p/a.ts"]);
  const mod = { id: "/p/a.ts" };
  const graphCalls = [];
  const viaGraph = await invalidateVitestFile({
    server: { moduleGraph: { getModuleById: (id) => (id === "/p/a.ts" ? mod : null), invalidateModule: (m) => graphCalls.push(m) } },
  }, "/p/a.ts");
  assert.equal(viaGraph, true);
  assert.deepEqual(graphCalls, [mod]);
  assert.equal(await invalidateVitestFile({}, "/p/a.ts"), false);
});

function passTask(name) {
  return { name, result: { state: "pass" } };
}

function makeFakeVitest(behaviour) {
  class FakeVitest {
    constructor(reporter) {
      this.reporter = reporter;
      this.invalidated = [];
      this.reranSpecs = null;
      this.ranSpecs = null;
      this.closed = false;
      this.server = { moduleGraph: behaviour.moduleGraph ?? null };
      if (behaviour.noInvalidateFile) this.invalidateFile = undefined;
    }
    async invalidateFile(id) {
      this.invalidated.push(id);
    }
    async globTestSpecifications() {
      return behaviour.specs().map((filePath) => ({ moduleId: filePath, filepath: filePath }));
    }
    async rerunTestSpecifications(specs) {
      this.reranSpecs = specs;
      if (!behaviour.hang) queueMicrotask(() => this.reporter.onFinished(behaviour.resultsFor(specs)));
    }
    async runTestSpecifications(specs) {
      this.ranSpecs = specs;
      if (!behaviour.hang) queueMicrotask(() => this.reporter.onFinished(behaviour.resultsFor(specs)));
    }
    async close() {
      this.closed = true;
    }
  }
  return FakeVitest;
}

function fakeVitestRunner(behaviour, extraDeps = {}) {
  const capture = { created: [], fake: null };
  const FakeVitest = makeFakeVitest(behaviour);
  const runner = createVitestRunner({
    loadVitest: async () => ({
      createVitest: async (mode, options, viteOverrides) => {
        capture.created.push({ mode, options, viteOverrides });
        const reporter = options.reporters[0];
        const fake = new FakeVitest(reporter);
        capture.fake = fake;
        reporter.onInit?.(fake);
        reporter.onCollected?.(behaviour.initialFiles());
        queueMicrotask(() => reporter.onFinished(behaviour.initialFiles()));
        return fake;
      },
    }),
    ...extraDeps,
  });
  return { runner, capture };
}

function fakeCliResult(passedCount = 3) {
  return {
    exitCode: 0,
    stdout: JSON.stringify({
      numPassedTests: passedCount, numFailedTests: 0, numPendingTests: 1, numTodoTests: 0,
      testResults: [{ name: "/p/a.test.ts", assertionResults: [{ status: "passed", fullName: "ok" }] }],
    }),
    stderr: "",
  };
}

test("vitest warm run invalidates by forward-slash id and reruns dependents only", async (t) => {
  const root = tempDir(t);
  const reports = path.join(root, "reports");
  const depFile = write(root, "src/dep.ts", "export const dep = 1;\n");
  const utilFile = write(root, "src/util.ts", "export const util = 2;\n");
  const depTest = write(root, "test/dep.test.ts", "import { dep } from '../src/dep';\n");
  const otherTest = write(root, "test/other.test.ts", "import { util } from '../src/util';\n");
  const graph = new Map([
    [depFile.split("\\").join("/"), { id: depFile, importers: new Set([{ id: depTest }]) }],
    [utilFile.split("\\").join("/"), { id: utilFile, importers: new Set([{ id: otherTest }]) }],
  ]);
  const behaviour = {
    specs: () => [depTest, otherTest],
    initialFiles: () => [depTest, otherTest].map((filepath) => ({ filepath, tasks: [passTask("t")] })),
    resultsFor: (specs) => specs.map((spec) => ({ filepath: spec.moduleId, tasks: [passTask("a"), passTask("b")] })),
    moduleGraph: { getModuleById: (id) => graph.get(id.split("\\").join("/")) ?? null },
  };
  const { runner, capture } = fakeVitestRunner(behaviour, { reportsDir: reports });
  const result = await runner.handle("runAffected", { projectRoot: root, changedFiles: [depFile], maxFailures: 5 });
  assert.equal(result.passed, true);
  assert.equal(result.usedFallbackCli, false);
  assert.equal(result.passedCount, 2);
  assert.deepEqual(capture.fake.invalidated, [depFile.split(path.sep).join("/")]);
  assert.deepEqual(capture.fake.reranSpecs.map((spec) => spec.moduleId), [depTest]);
  assert.equal(capture.created.length, 1);
  assert.equal(capture.created[0].options.watch, true);
  assert.equal(capture.created[0].options.isolate, true);
  assert.equal(capture.created[0].viteOverrides.server.watch, null);
  const reportsOnDisk = fs.readdirSync(reports);
  assert.equal(reportsOnDisk.length, 1);
  const report = JSON.parse(fs.readFileSync(path.join(reports, reportsOnDisk[0]), "utf8"));
  assert.equal(report.passed, true);
  assert.equal(report.specifications, 1);
  const stats = await runner.handle("stats", {});
  assert.equal(stats.liveInstances, 1);
  assert.equal(stats.knownSpecifications, 2);
});

test("vitest warm run picks up new test files and drops deleted ones from tracking", async (t) => {
  const root = tempDir(t);
  const depFile = write(root, "src/dep.ts", "export const dep = 1;\n");
  const depTest = write(root, "test/dep.test.ts", "import { dep } from '../src/dep';\n");
  write(root, "src/unrelated.ts", "export const u = 0;\n");
  let specList = [depTest];
  const graph = new Map([[depFile.split("\\").join("/"), { id: depFile, importers: new Set([{ id: depTest }]) }]]);
  const behaviour = {
    specs: () => [...specList],
    initialFiles: () => [depTest].map((filepath) => ({ filepath, tasks: [passTask("t")] })),
    resultsFor: (specs) => specs.map((spec) => ({ filepath: spec.moduleId, tasks: [passTask("a")] })),
    moduleGraph: { getModuleById: (id) => graph.get(id.split("\\").join("/")) ?? null },
  };
  const { runner, capture } = fakeVitestRunner(behaviour, { reportsDir: path.join(root, "reports") });
  await runner.handle("runAffected", { projectRoot: root, changedFiles: [depFile], maxFailures: 5 });
  const newTest = write(root, "test/new.test.ts", "export {};\n");
  specList = [depTest, newTest];
  const second = await runner.handle("runAffected", {
    projectRoot: root,
    changedFiles: [path.join(root, "src/unrelated.ts")],
    maxFailures: 5,
  });
  assert.equal(second.passed, true);
  assert.deepEqual(capture.fake.reranSpecs.map((spec) => spec.moduleId), [newTest]);
  specList = [depTest];
  const third = await runner.handle("runAffected", { projectRoot: root, changedFiles: [], maxFailures: 5 });
  assert.equal(third.passed, true);
  assert.equal(third.output, "no affected test specifications");
  const stats = await runner.handle("stats", {});
  assert.equal(stats.knownSpecifications, 1);
});

test("vitest warm run selects tests through vi.mock reverse edges", async (t) => {
  const root = tempDir(t);
  const depFile = write(root, "src/dep.ts", "export const dep = 1;\n");
  const mockTest = write(root, "test/mock.test.ts", "vi.mock('../src/dep');\nimport { dep } from '../src/dep';\n");
  const behaviour = {
    specs: () => [mockTest],
    initialFiles: () => [{ filepath: mockTest, tasks: [passTask("t")] }],
    resultsFor: (specs) => specs.map((spec) => ({ filepath: spec.moduleId, tasks: [passTask("a")] })),
    moduleGraph: { getModuleById: () => null },
  };
  const { runner, capture } = fakeVitestRunner(behaviour, { reportsDir: path.join(root, "reports") });
  const result = await runner.handle("runAffected", { projectRoot: root, changedFiles: [depFile], maxFailures: 5 });
  assert.equal(result.passed, true);
  assert.equal(result.usedFallbackCli, false);
  assert.deepEqual(capture.fake.reranSpecs.map((spec) => spec.moduleId), [mockTest]);
});

test("vitest falls back to --related when alias resolution is uncertain or the graph is missing", async (t) => {
  const root = tempDir(t);
  const depFile = write(root, "src/dep.ts", "export const dep = 1;\n");
  const depTest = write(root, "test/dep.test.ts", "import { dep } from '@/dep';\n");
  write(root, "vite.config.mjs", "export default { resolve: { alias: { '@': '/src' } } };\n");
  const cliCalls = [];
  const behaviour = {
    specs: () => [depTest],
    initialFiles: () => [{ filepath: depTest, tasks: [passTask("t")] }],
    resultsFor: (specs) => specs.map((spec) => ({ filepath: spec.moduleId, tasks: [passTask("a")] })),
    moduleGraph: { getModuleById: () => null },
  };
  const { runner, capture } = fakeVitestRunner(behaviour, {
    reportsDir: path.join(root, "reports"),
    runCli: async ({ args }) => { cliCalls.push(args); return fakeCliResult(3); },
  });
  const result = await runner.handle("runAffected", { projectRoot: root, changedFiles: [depFile], maxFailures: 5 });
  assert.equal(result.usedFallbackCli, true);
  assert.equal(result.passedCount, 3);
  assert.equal(capture.fake.reranSpecs, null);
  assert.ok(cliCalls[0].includes("--related"));
  assert.ok(cliCalls[0].includes(depFile));

  const bareRoot = tempDir(t);
  const bareDep = write(bareRoot, "src/dep.ts", "export const dep = 1;\n");
  const bareTest = write(bareRoot, "test/dep.test.ts", "import { dep } from '../src/dep';\n");
  const bareCliCalls = [];
  const bareBehaviour = {
    noInvalidateFile: true,
    specs: () => [bareTest],
    initialFiles: () => [{ filepath: bareTest, tasks: [passTask("t")] }],
    resultsFor: (specs) => specs.map((spec) => ({ filepath: spec.moduleId, tasks: [passTask("a")] })),
    moduleGraph: null,
  };
  const bare = fakeVitestRunner(bareBehaviour, {
    reportsDir: path.join(bareRoot, "reports"),
    runCli: async ({ args }) => { bareCliCalls.push(args); return fakeCliResult(1); },
  });
  const bareResult = await bare.runner.handle("runAffected", { projectRoot: bareRoot, changedFiles: [bareDep], maxFailures: 5 });
  assert.equal(bareResult.usedFallbackCli, true);
  assert.ok(bareCliCalls[0].includes("--related"));
  assert.equal(bare.capture.fake.reranSpecs, null);
});

test("vitest routes browser-mode projects to the CLI stage without the warm instance", async (t) => {
  const root = tempDir(t);
  const depFile = write(root, "src/dep.ts", "export const dep = 1;\n");
  write(root, "vitest.config.ts", "export default { test: { browser: { enabled: true, provider: 'playwright' } } };\n");
  const cliCalls = [];
  const { runner, capture } = fakeVitestRunner({
    specs: () => [],
    initialFiles: () => [],
    resultsFor: () => [],
    moduleGraph: null,
  }, {
    reportsDir: path.join(root, "reports"),
    runCli: async ({ args }) => { cliCalls.push(args); return fakeCliResult(2); },
  });
  const result = await runner.handle("runAffected", { projectRoot: root, changedFiles: [depFile], maxFailures: 5 });
  assert.equal(result.usedFallbackCli, true);
  assert.equal(result.passedCount, 2);
  assert.equal(capture.created.length, 0, "browser mode never creates the warm instance");
  assert.ok(!cliCalls[0].includes("--related"));
});

test("vitest runAll reruns every specification and timeout resets the instance", async (t) => {
  const root = tempDir(t);
  const firstTest = write(root, "a.test.ts", "export {};\n");
  const secondTest = write(root, "b.test.ts", "export {};\n");
  const behaviour = {
    specs: () => [firstTest, secondTest],
    initialFiles: () => [firstTest, secondTest].map((filepath) => ({ filepath, tasks: [passTask("t")] })),
    resultsFor: (specs) => specs.map((spec) => ({ filepath: spec.moduleId, tasks: [passTask("a"), passTask("b"), passTask("c")] })),
    moduleGraph: { getModuleById: () => null },
  };
  const { runner, capture } = fakeVitestRunner(behaviour, { reportsDir: path.join(root, "reports") });
  const all = await runner.handle("runAll", { projectRoot: root, changedFiles: [], maxFailures: 5 });
  assert.equal(all.passed, true);
  assert.equal(all.passedCount, 6);
  assert.equal(capture.fake.reranSpecs.length, 2);

  const hang = fakeVitestRunner({ ...behaviour, hang: true }, {
    reportsDir: path.join(root, "reports-hang"),
    runTimeoutMs: 40,
  });
  const timed = await hang.runner.handle("runAffected", {
    projectRoot: root,
    changedFiles: [firstTest],
    maxFailures: 5,
  });
  assert.equal(timed.passed, false);
  assert.match(timed.failures[0], /timed out/);
  assert.equal(hang.capture.fake.closed, true);
});

test("vitest falls back to the CLI when warming fails, and fails honestly when both are missing", async (t) => {
  const root = tempDir(t);
  const depFile = write(root, "src/dep.ts", "export const dep = 1;\n");
  const prerequisite = () => { const error = new Error("vitest is not installed; run the package install"); error.isPrerequisite = true; error.code = "PrerequisiteMissing"; return error; };
  const cliCalls = [];
  const fallback = createVitestRunner({
    loadVitest: async () => { throw prerequisite(); },
    runCli: async ({ args }) => { cliCalls.push(args); return fakeCliResult(4); },
    reportsDir: path.join(root, "reports"),
  });
  const fellBack = await fallback.handle("runAffected", { projectRoot: root, changedFiles: [depFile], maxFailures: 5 });
  assert.equal(fellBack.usedFallbackCli, true);
  assert.equal(fellBack.passedCount, 4);
  assert.ok(cliCalls[0].includes("--related"));

  const missing = createVitestRunner({
    loadVitest: async () => { throw prerequisite(); },
    runCli: async () => { throw prerequisite(); },
    reportsDir: path.join(root, "reports-missing"),
  });
  const failed = await missing.handle("runAffected", { projectRoot: root, changedFiles: [depFile], maxFailures: 5 });
  assert.equal(failed.passed, false);
  assert.equal(failed.usedFallbackCli, false);
  assert.match(failed.failures[0], /vitest is not installed/);
});

test("vitest runner handles ping, stats, unknown methods, and invalid params", async (t) => {
  const root = tempDir(t);
  const { runner } = fakeVitestRunner({
    specs: () => [],
    initialFiles: () => [],
    resultsFor: () => [],
    moduleGraph: null,
  }, { reportsDir: path.join(root, "reports") });
  assert.deepEqual(await runner.handle("ping", {}), { pong: true, pid: process.pid });
  const stats = await runner.handle("stats", {});
  assert.equal(typeof stats.rssBytes, "number");
  assert.equal(stats.knownSpecifications, 0);
  await assert.rejects(() => runner.handle("nope", {}), (error) => error.code === "UnknownMethod");
  await assert.rejects(() => runner.handle("runAffected", {}), (error) => error.code === "InvalidParams");
});

function runWorker(scriptName, requests, env = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [path.join(workersDir, scriptName)], {
      stdio: ["pipe", "pipe", "pipe"],
      env: { ...process.env, ...env },
    });
    let stdout = "";
    let stderr = "";
    const timer = setTimeout(() => {
      child.kill();
      reject(new Error(`${scriptName} timed out; stdout=${stdout} stderr=${stderr}`));
    }, 15000);
    child.stdout.on("data", (chunk) => { stdout += chunk.toString("utf8"); });
    child.stderr.on("data", (chunk) => { stderr += chunk.toString("utf8"); });
    child.on("error", (error) => { clearTimeout(timer); reject(error); });
    child.on("close", () => {
      clearTimeout(timer);
      resolve(stdout.trim().split("\n").filter(Boolean).map((line) => JSON.parse(line)));
    });
    for (const request of requests) child.stdin.write(`${JSON.stringify(request)}\n`);
    child.stdin.end();
  });
}

test("eslint worker speaks NDJSON over stdio and advises when eslint is absent", async (t) => {
  const root = tempDir(t);
  const aFile = write(root, "src/a.ts", "export const a = 1;\n");
  const responses = await runWorker("eslint-runner.mjs", [
    { id: 1, method: "ping", params: {} },
    { id: 2, method: "lint", params: { projectRoot: root, files: [aFile] } },
    { id: 3, method: "fix", params: { projectRoot: root, files: [aFile] } },
    { id: 4, method: "bogus", params: {} },
  ]);
  assert.equal(responses.length, 4);
  assert.equal(responses[0].ok, true);
  assert.equal(responses[0].result.pong, true);
  assert.equal(responses[1].ok, true);
  assert.match(responses[1].result.prerequisiteAdvisory, /eslint is not installed/);
  assert.deepEqual(responses[2].result.fixes, []);
  assert.equal(responses[3].ok, false);
  assert.equal(responses[3].error.code, "UnknownMethod");
});

test("vitest worker speaks NDJSON over stdio and fails honestly when vitest is absent", async (t) => {
  const root = tempDir(t);
  const home = path.join(root, "home");
  fs.mkdirSync(home, { recursive: true });
  const responses = await runWorker("vitest-runner.mjs", [
    { id: 1, method: "ping", params: {} },
    { id: 2, method: "runAffected", params: { projectRoot: root, changedFiles: [path.join(root, "src/a.ts")], maxFailures: 5 } },
    { id: 3, method: "bogus", params: {} },
  ], { XDG_DATA_HOME: home });
  assert.equal(responses.length, 3);
  assert.equal(responses[0].result.pong, true);
  assert.equal(responses[1].ok, true);
  assert.equal(responses[1].result.passed, false);
  assert.equal(responses[1].result.usedFallbackCli, false);
  assert.match(responses[1].result.failures[0], /vitest is not installed/);
  assert.equal(responses[2].ok, false);
  assert.equal(responses[2].error.code, "UnknownMethod");
});
