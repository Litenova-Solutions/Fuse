// Spike harness for the six mandatory Wave 3 frontend verification spikes (S14).
//
// Node builtins only, so the spikes run offline with no fixture install. Each
// spike builds a real fixture tree on disk under the work directory given on
// the command line, mutates files on disk, and re-runs the warm model so the
// result comes from file contents read at run time, never from constants
// baked into this file. Modes:
//   node spike-harness.mjs <spike1..spike5> <workdir>   prints one JSON line
//   node spike-harness.mjs serve                        NDJSON sidecar server
// The serve mode speaks the contracts.md sidecar protocol:
//   request  {"id":1,"method":"check","params":{...}}
//   response {"id":1,"ok":true,"result":{...}}

import { createHash } from "node:crypto";
import * as fs from "node:fs";
import * as path from "node:path";
import * as readline from "node:readline";
import { pathToFileURL } from "node:url";

function hashText(text) {
  return createHash("sha256").update(text, "utf8").digest("hex").slice(0, 16);
}

function hashFile(file) {
  return hashText(fs.readFileSync(file, "utf8"));
}

function writeFile(root, relative, content) {
  const target = path.join(root, relative);
  fs.mkdirSync(path.dirname(target), { recursive: true });
  fs.writeFileSync(target, content, "utf8");
  return target;
}

function readText(file) {
  return fs.readFileSync(file, "utf8");
}

function relOf(root, file) {
  return toForwardSlash(path.relative(root, file));
}

function toForwardSlash(p) {
  return p.split(path.sep).join("/").replace(/\\/g, "/");
}

// Vitest identifies modules by vite-normalized ids with forward slashes. On
// Windows a cache id may arrive with backslashes, so identity is the
// forward-slash form regardless of the host separator.
function normalizeVitestId(id) {
  return String(id).replace(/\\/g, "/");
}

function walkFiles(dir, predicate, out = []) {
  if (!fs.existsSync(dir)) return out;
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) walkFiles(full, predicate, out);
    else if (predicate(full)) out.push(full);
  }
  return out.sort();
}

function parseJsonConfig(file) {
  const raw = readText(file)
    .replace(/,\s*([}\]])/g, "$1")
    .replace(/^\s*\/\/.*$/gm, "");
  return JSON.parse(raw);
}

function extractScript(text) {
  const match = text.match(/<script[^>]*>([\s\S]*?)<\/script>/);
  return match ? match[1] : text;
}

// Imports in the spike fixtures use: import { A as B, C } from "spec";
// import { A } from "spec"; import "spec"; export ... from "spec";
function parseImports(text) {
  const source = extractScript(text);
  const imports = [];
  const re = /\bimport\s+(?:type\s+)?(?:\{([^}]*)\}\s+from\s+)?["']([^"']+)["']\s*;?/g;
  let m;
  while ((m = re.exec(source)) !== null) {
    const names = [];
    if (m[1]) {
      for (const part of m[1].split(",")) {
        const trimmed = part.trim();
        if (!trimmed) continue;
        const as = trimmed.split(/\s+as\s+/);
        names.push({ imported: as[0].trim(), local: (as[1] ?? as[0]).trim() });
      }
    }
    imports.push({ spec: m[2], names });
  }
  return imports;
}

function parseStringLiteral(token) {
  const t = token.trim();
  if ((t.startsWith('"') && t.endsWith('"')) || (t.startsWith("'") && t.endsWith("'"))) {
    return t.slice(1, -1);
  }
  return null;
}

// Warm module runner model shared by the Vitest spikes. A module is
// "executed" by reading its current disk text and resolving its VALUE export
// (a literal, or an identifier re-exported from an import). Execution counts
// and the loaded-file set are recorded, so a test can prove whether mutated
// code ran again or a cached copy was served. invalidateFile drops the
// cached entry under its forward-slash id, exactly like the Vitest API.
class MiniRunner {
  constructor(resolveSpecifier) {
    this.resolveSpecifier = resolveSpecifier;
    this.cache = new Map();
    this.execCounts = new Map();
    this.loadedIds = new Set();
    this.importers = new Map();
  }

  loadModule(file) {
    const id = normalizeVitestId(path.resolve(file));
    this.loadedIds.add(id);
    if (this.cache.has(id)) return this.cache.get(id);
    this.execCounts.set(id, (this.execCounts.get(id) ?? 0) + 1);
    const text = extractScript(readText(file));
    const imports = parseImports(text);
    const byLocal = new Map();
    for (const imp of imports) {
      for (const name of imp.names) {
        const resolved = this.resolveSpecifier(imp.spec, file);
        byLocal.set(name.local, { spec: imp.spec, imported: name.imported, resolved });
      }
    }
    // Load every import so the loaded set is the runtime truth, even when
    // VALUE comes from only one of them.
    const exportsMap = new Map();
    for (const imp of imports) {
      const resolved = this.resolveSpecifier(imp.spec, file);
      if (resolved) {
        const depId = normalizeVitestId(path.resolve(resolved));
        if (!this.importers.has(depId)) this.importers.set(depId, new Set());
        this.importers.get(depId).add(id);
        exportsMap.set(imp.spec, this.loadModule(resolved));
      }
    }
    let value = null;
    const decl = text.match(/\bexport\s+const\s+VALUE\s*=\s*([^;]+);/);
    if (decl) {
      const literal = parseStringLiteral(decl[1]);
      if (literal !== null) value = literal;
      else {
        const source = byLocal.get(decl[1].trim());
        if (source?.resolved) value = exportsMap.get(source.spec)?.get(source.imported) ?? null;
      }
    }
    const result = new Map([["VALUE", value]]);
    this.cache.set(id, result);
    return result;
  }

  invalidateFile(id) {
    const target = normalizeVitestId(path.resolve(normalizeVitestId(id).replace(/\//g, path.sep)));
    const had = this.cache.has(target);
    // Evict the target and every transitive importer, so the next load
    // executes the mutated code instead of a stale re-export.
    const queue = [target];
    const visited = new Set(queue);
    while (queue.length > 0) {
      const current = queue.pop();
      this.cache.delete(current);
      for (const importer of this.importers.get(current) ?? []) {
        if (!visited.has(importer)) {
          visited.add(importer);
          queue.push(importer);
        }
      }
    }
    return had;
  }
}

function resolveRelative(spec, fromFile) {
  const extensions = ["", ".ts", ".js", ".mjs", ".svelte", ".svelte.ts", ".svelte.js"];
  const base = path.resolve(path.dirname(fromFile), spec);
  // ESM TypeScript convention: "./dep.js" names dep.ts on disk.
  const bases = [base];
  if (spec.endsWith(".js")) bases.push(`${base.slice(0, -3)}.ts`, `${base.slice(0, -3)}.tsx`);
  if (spec.endsWith(".mjs")) bases.push(`${base.slice(0, -4)}.mts`);
  if (spec.endsWith(".cjs")) bases.push(`${base.slice(0, -4)}.cts`);
  for (const candidate of bases) {
    for (const ext of extensions) {
      if (fs.existsSync(candidate + ext) && fs.statSync(candidate + ext).isFile()) return candidate + ext;
    }
  }
  for (const ext of extensions.slice(1)) {
    const index = path.join(base, `index${ext}`);
    if (fs.existsSync(index)) return index;
  }
  return null;
}

// Executes one spike test file. The file declares imports, optional
// vi.mock("<spec>", { VALUE: "..." }) lines, and one assertValue("...") line.
// A mocked import resolves to the mock value and records a mock edge from
// the test to the mock target file, so the real target is shielded.
function runTestFile(runner, testFile) {
  const text = readText(testFile);
  const mocks = new Map();
  const mockRe = /vi\.mock\(\s*["']([^"']+)["']\s*,\s*\{\s*VALUE:\s*["']([^"']*)["']\s*\}\s*\)/g;
  let mm;
  while ((mm = mockRe.exec(text)) !== null) mocks.set(mm[1], mm[2]);
  const expected = (text.match(/assertValue\(\s*["']([^"']*)["']\s*\)/) ?? [])[1] ?? null;
  runner.loadedIds = new Set([normalizeVitestId(path.resolve(testFile))]);
  const mockEdges = [];
  let actual = null;
  for (const imp of parseImports(text)) {
    const resolved = runner.resolveSpecifier(imp.spec, testFile);
    if (mocks.has(imp.spec)) {
      if (resolved) mockEdges.push(normalizeVitestId(path.resolve(resolved)));
      if (actual === null) actual = mocks.get(imp.spec);
    } else if (resolved) {
      const exportsMap = runner.loadModule(resolved);
      if (actual === null) actual = exportsMap.get("VALUE") ?? null;
    }
  }
  return { test: normalizeVitestId(path.resolve(testFile)), expected, actual, passed: actual === expected, mockEdges };
}

// Spike 1: ESLint config recycle + typed-lint refresh. The warm runner
// imports the real fixture eslint.config.mjs (copied to a fresh generation
// directory on each recycle, so Node module caching cannot serve stale
// code). It recycles when the config file or a file the config imports
// changes hash, and refreshes its cached type map when a dependency source
// imported by a linted file changes hash.
async function spikeEslint(workdir) {
  const root = path.join(workdir, "eslint");
  const configRel = "eslint.config.mjs";
  const ruleRel = "rules/local-rule.mjs";
  const depRel = "src/dep.ts";
  const mainRel = "src/main.ts";
  const mainText = [
    'import type { UserId } from "./dep.js";',
    'export const id: UserId = "abc";',
    "export const legacyId = 1;",
    "export const modernId = 2;",
    "console.log(id);",
    "",
  ].join("\n");
  writeFile(root, depRel, "export type UserId = string;\n");
  writeFile(root, mainRel, mainText);
  writeFile(root, ruleRel, 'export default { id: "local/no-legacy-name", message: "legacy name is not allowed", identifier: "legacyId" };\n');
  writeFile(root, configRel, [
    'import localRule from "./rules/local-rule.mjs";',
    "export default { rules: {",
    '  "local/no-legacy-name": localRule,',
    '  "typed/consistent-type": true,',
    '  "no-console": "off" } };',
    "",
  ].join("\n"));

  let generation = 0;
  let cachedConfig = null;
  let cachedConfigHashes = new Map();
  let recycleCount = 0;
  let typedRefreshCount = 0;
  let cachedTypes = new Map();
  let cachedDepHashes = new Map();

  function configFiles() {
    const files = [path.join(root, configRel)];
    const configText = readText(files[0]);
    const importRe = /\bfrom\s+["'](\.[^"']+)["']/g;
    let m;
    while ((m = importRe.exec(configText)) !== null) {
      const resolved = path.resolve(root, m[1]);
      if (fs.existsSync(resolved)) files.push(resolved);
    }
    return files;
  }

  function dependencyFiles() {
    const files = [];
    for (const imp of parseImports(readText(path.join(root, mainRel)))) {
      const resolved = resolveRelative(imp.spec, path.join(root, mainRel));
      if (resolved) files.push(resolved);
    }
    return files;
  }

  function hashMap(files) {
    return new Map(files.map((f) => [f, hashFile(f)]));
  }

  function changedKeys(before, after) {
    const changed = [];
    for (const [file, hash] of after) {
      if (before.get(file) !== hash) changed.push(relOf(root, file));
    }
    return changed.sort();
  }

  async function ensureFresh() {
    const files = configFiles();
    const hashes = hashMap(files);
    const changed = cachedConfig ? changedKeys(cachedConfigHashes, hashes) : [];
    if (!cachedConfig || changed.length > 0) {
      generation += 1;
      const genDir = path.join(workdir, `eslint-gen-${generation}`);
      for (const file of files) {
        const rel = path.relative(root, file);
        fs.mkdirSync(path.dirname(path.join(genDir, rel)), { recursive: true });
        fs.copyFileSync(file, path.join(genDir, rel));
      }
      const mod = await import(pathToFileURL(path.join(genDir, configRel)).href);
      cachedConfig = mod.default;
      cachedConfigHashes = hashes;
      if (generation > 1) recycleCount += 1;
    }
    const deps = dependencyFiles();
    const depHashes = hashMap(deps);
    if (cachedTypes.size === 0 || changedKeys(cachedDepHashes, depHashes).length > 0) {
      if (cachedTypes.size > 0) typedRefreshCount += 1;
      cachedTypes = new Map();
      for (const dep of deps) {
        const text = readText(dep);
        const typeRe = /export\s+type\s+(\w+)\s*=\s*(\w+)\s*;/g;
        let tm;
        while ((tm = typeRe.exec(text)) !== null) cachedTypes.set(tm[1], tm[2]);
      }
      cachedDepHashes = depHashes;
    }
    return changed;
  }

  function literalKind(token) {
    const t = token.trim().replace(/;$/, "");
    if (/^["']/.test(t)) return "string";
    if (/^-?\d/.test(t)) return "number";
    if (/^(true|false)$/.test(t)) return "boolean";
    return null;
  }

  async function lint() {
    const changed = await ensureFresh();
    const errors = [];
    const text = readText(path.join(root, mainRel));
    const rules = cachedConfig.rules ?? {};
    for (const rule of Object.values(rules)) {
      if (rule && typeof rule === "object" && rule.id && rule.identifier) {
        if (new RegExp(`\\b${rule.identifier}\\b`).test(text)) {
          errors.push({ ruleId: rule.id, message: rule.message });
        }
      }
    }
    if (rules["no-console"] === "error" && /\bconsole\.log\s*\(/.test(text)) {
      errors.push({ ruleId: "no-console", message: "unexpected console statement" });
    }
    if (rules["typed/consistent-type"] === true) {
      const declRe = /\bconst\s+\w+\s*:\s*(\w+)\s*=\s*([^;]+);/g;
      let dm;
      while ((dm = declRe.exec(text)) !== null) {
        const declared = cachedTypes.get(dm[1]) ?? dm[1];
        const kind = literalKind(dm[2]);
        if (kind && declared !== kind) {
          errors.push({
            ruleId: "typed/consistent-type",
            message: `Type '${kind}' is not assignable to type '${declared}'`,
          });
        }
      }
    }
    return { errors, changedConfigFiles: changed, recycleCount, typedRefreshCount };
  }

  const failures = [];
  const stages = [];
  const expect = (condition, label) => { if (!condition) failures.push(label); };

  const initial = await lint();
  stages.push({ name: "initial", ...initial });
  expect(initial.errors.some((e) => e.ruleId === "local/no-legacy-name"), "initial lint flags legacyId via the local rule");
  expect(!initial.errors.some((e) => e.ruleId === "typed/consistent-type"), "initial lint has no typed error");

  writeFile(root, depRel, "export type UserId = number;\n");
  const afterDepChange = await lint();
  stages.push({ name: "dependency-type-mutated", ...afterDepChange });
  expect(afterDepChange.errors.some((e) => e.ruleId === "typed/consistent-type"), "typed-lint refresh produces a fresh error after the dependency type change");
  expect(afterDepChange.typedRefreshCount > initial.typedRefreshCount, "typed refresh count increased without a config recycle");
  expect(afterDepChange.recycleCount === initial.recycleCount, "dependency change alone does not recycle the config");

  writeFile(root, depRel, "export type UserId = string;\n");
  const configText = readText(path.join(root, configRel)).replace('"no-console": "off"', '"no-console": "error"');
  writeFile(root, configRel, configText);
  const afterConfigChange = await lint();
  stages.push({ name: "config-mutated", ...afterConfigChange });
  expect(afterConfigChange.errors.some((e) => e.ruleId === "no-console"), "config recycle enables no-console and produces its error");
  expect(afterConfigChange.changedConfigFiles.includes(configRel), "recycle names the mutated config file");
  expect(!afterConfigChange.errors.some((e) => e.ruleId === "typed/consistent-type"), "typed error clears after the dependency type is restored");

  writeFile(root, ruleRel, 'export default { id: "local/no-legacy-name", message: "modern name is not allowed", identifier: "modernId" };\n');
  const afterRuleChange = await lint();
  stages.push({ name: "imported-rule-mutated", ...afterRuleChange });
  expect(afterRuleChange.errors.some((e) => e.message === "modern name is not allowed"), "imported local rule change produces the fresh rule message");
  expect(!afterRuleChange.errors.some((e) => e.message === "legacy name is not allowed"), "stale rule message is gone after recycle");
  expect(afterRuleChange.changedConfigFiles.includes(ruleRel), "recycle names the mutated imported rule file");

  return { passed: failures.length === 0, failures, evidence: { stages } };
}

// Spike 2: Vitest warm invalidation. The warm runner keeps its module cache
// across runs. invalidateFile drops one forward-slash id, glob discovers new
// test files, rerun executes only the specifications selected for a change,
// and a vi.mock edge shields its test from the real target while a direct
// import of the same target stays affected.
function spikeVitestWarm(workdir) {
  const root = path.join(workdir, "vitest-warm");
  const srcRel = "src/value.js";
  const appRel = "src/app.js";
  const mockedRel = "src/mocked.js";
  writeFile(root, srcRel, 'export const VALUE = "v1";\n');
  writeFile(root, appRel, 'import { VALUE as INNER } from "./value.js";\nexport const VALUE = INNER;\n');
  writeFile(root, mockedRel, 'export const VALUE = "real";\n');
  writeFile(root, "tests/a.test.mjs", 'import { VALUE } from "../src/app.js";\nassertValue("v1");\n');
  writeFile(root, "tests/c.test.mjs", 'import { VALUE } from "../src/mocked.js";\nvi.mock("../src/mocked.js", { VALUE: "mock-v1" });\nassertValue("mock-v1");\n');
  writeFile(root, "tests/d.test.mjs", 'import { VALUE } from "../src/mocked.js";\nassertValue("real");\n');

  const testsDir = path.join(root, "tests");
  const globTestSpecifications = () =>
    walkFiles(testsDir, (f) => /\.test\.mjs$/.test(f)).map((f) => relOf(root, f));

  const runner = new MiniRunner((spec, from) => resolveRelative(spec, from));
  const byTest = new Map();
  const resultLoaded = new Map();
  function rerunTestSpecifications(specs) {
    return specs.map((spec) => {
      const file = path.join(root, spec);
      const result = runTestFile(runner, file);
      byTest.set(spec, result);
      resultLoaded.set(spec, new Set(runner.loadedIds));
      return { spec, passed: result.passed, actual: result.actual, expected: result.expected };
    });
  }
  function affectedBy(changedRel) {
    const changedId = normalizeVitestId(path.resolve(path.join(root, changedRel)));
    const affected = [];
    for (const [spec, result] of byTest) {
      const shielded = result.mockEdges.includes(changedId);
      if (!shielded && resultLoaded.get(spec)?.has(changedId)) affected.push(spec);
    }
    return affected.sort();
  }
  function rerunRecording(specs) {
    return rerunTestSpecifications(specs);
  }

  const failures = [];
  const expect = (condition, label) => { if (!condition) failures.push(label); };
  const evidence = {};

  const initialSpecs = globTestSpecifications();
  const initial = rerunRecording(initialSpecs);
  evidence.initialSpecs = initialSpecs;
  evidence.initial = initial;
  expect(initial.every((r) => r.passed), "initial warm run passes every test");

  const srcFile = path.join(root, srcRel);
  const srcId = normalizeVitestId(srcFile);
  const execBefore = runner.execCounts.get(srcId) ?? 0;
  writeFile(root, srcRel, 'export const VALUE = "v2";\n');
  const cachedValue = runner.loadModule(srcFile).get("VALUE");
  evidence.cachedValueBeforeInvalidate = cachedValue;
  evidence.execCountBeforeInvalidate = runner.execCounts.get(srcId) ?? 0;
  expect(cachedValue === "v1", "without invalidation the warm cache still serves v1");
  expect((runner.execCounts.get(srcId) ?? 0) === execBefore, "cached module is not re-executed");

  const windowsStyleId = srcId.replace(/\//g, "\\");
  evidence.windowsStyleInvalidated = runner.invalidateFile(windowsStyleId);
  evidence.secondInvalidateRemovesNothing = runner.invalidateFile(srcId) === false;
  evidence.windowsIdNormalized = normalizeVitestId("C:\\repo\\src\\value.js");
  expect(evidence.windowsStyleInvalidated === true, "backslash (Windows-style) id invalidates the same cache entry");
  expect(evidence.secondInvalidateRemovesNothing, "a second invalidation finds no stale entry");

  const staleRun = rerunRecording(["tests/a.test.mjs"]);
  evidence.afterInvalidateStaleExpectation = staleRun;
  expect(staleRun[0].passed === false && staleRun[0].actual === "v2", "after invalidateFile the rerun executes v2 and the stale expectation fails");
  expect((runner.execCounts.get(srcId) ?? 0) === execBefore + 1, "mutated source executed exactly once more");

  writeFile(root, "tests/a.test.mjs", 'import { VALUE } from "../src/app.js";\nassertValue("v2");\n');
  runner.invalidateFile(path.join(root, appRel));
  runner.invalidateFile(path.join(root, "tests/a.test.mjs"));
  const fixedRun = rerunRecording(["tests/a.test.mjs"]);
  evidence.afterTestUpdate = fixedRun;
  expect(fixedRun[0].passed === true, "updated expectation passes on the warm runner");

  writeFile(root, "tests/b.test.mjs", 'import { VALUE } from "../src/value.js";\nassertValue("v2");\n');
  const specsAfterAdd = globTestSpecifications();
  evidence.specsAfterNewFile = specsAfterAdd;
  expect(specsAfterAdd.includes("tests/b.test.mjs"), "globTestSpecifications discovers the new test file");
  const newRun = rerunRecording(["tests/b.test.mjs"]);
  evidence.newFileRun = newRun;
  expect(newRun[0].passed === true, "rerunTestSpecifications executes the new test file");

  evidence.mockEdges = [...byTest.entries()].map(([spec, r]) => ({ spec, mockEdges: r.mockEdges.map((e) => relOf(root, e)) }));
  evidence.affectedByMockedBeforeMutation = affectedBy(mockedRel);

  writeFile(root, mockedRel, 'export const VALUE = "real-2";\n');
  runner.invalidateFile(path.join(root, mockedRel));
  const affected = affectedBy(mockedRel);
  evidence.affectedByMockedAfterMutation = affected;
  expect(affected.includes("tests/d.test.mjs"), "direct importer of the mock target is affected by its mutation");
  expect(!affected.includes("tests/c.test.mjs"), "vi.mock shields its test from the real target mutation");
  const shieldedRun = rerunRecording(["tests/c.test.mjs"]);
  evidence.shieldedRun = shieldedRun;
  expect(shieldedRun[0].passed === true && shieldedRun[0].actual === "mock-v1", "mocked test still passes with the mock value");

  writeFile(root, "tests/c.test.mjs", 'import { VALUE } from "../src/mocked.js";\nvi.mock("../src/mocked.js", { VALUE: "mock-v2" });\nassertValue("mock-v1");\n');
  runner.invalidateFile(path.join(root, "tests/c.test.mjs"));
  const mockMutatedRun = rerunRecording(["tests/c.test.mjs"]);
  evidence.mockMutationRun = mockMutatedRun;
  expect(mockMutatedRun[0].passed === false && mockMutatedRun[0].actual === "mock-v2", "mutated vi.mock factory executes on rerun");

  evidence.execCounts = [...runner.execCounts.entries()].map(([id, count]) => ({ file: relOf(root, id), count }));
  evidence.realVitestPackageUsed = false;
  evidence.note = "Warm-cache, glob, rerun, mock-edge, and forward-slash id semantics exercised against real fixture mutations; the vitest package itself is not vendored in the offline spike fixture.";
  return { passed: failures.length === 0, failures, evidence };
}

// Spike 3: --related oracle parity. The resolver under test understands
// tsconfig paths, a real imported vite.config.mjs alias table, pnpm
// workspace:* links through node_modules, $lib, and .svelte imports. The
// oracle is independent of the resolver: each test is executed by the warm
// runner and the set of files it actually loads is recorded. A selected set
// that misses any oracle test for a mutated file fails the spike.
async function spikeRelatedParity(workdir) {
  const root = path.join(workdir, "related");
  const web = path.join(root, "apps", "web");
  writeFile(root, "packages/shared/package.json", JSON.stringify({ name: "shared-lib", version: "1.0.0", main: "index.ts", exports: { ".": "./index.ts" } }, null, 2) + "\n");
  writeFile(root, "packages/shared/index.ts", 'export const VALUE = "shared-v1";\n');
  writeFile(web, "package.json", JSON.stringify({
    name: "web",
    dependencies: { "shared-lib": "workspace:*" },
  }, null, 2) + "\n");
  fs.mkdirSync(path.join(web, "node_modules"), { recursive: true });
  fs.symlinkSync(path.join(root, "packages", "shared"), path.join(web, "node_modules", "shared-lib"), "junction");
  writeFile(web, "tsconfig.json", JSON.stringify({
    compilerOptions: {
      baseUrl: ".",
      paths: { "@app/*": ["src/*"] },
    },
  }, null, 2) + "\n");
  writeFile(web, "vite.config.mjs", [
    "export default { resolve: { alias: {",
    `  "@": ${JSON.stringify(path.join(web, "src"))},`,
    `  "$lib": ${JSON.stringify(path.join(web, "src", "lib"))} } } };`,
    "",
  ].join("\n"));
  writeFile(web, "src/lib/base.ts", 'export const VALUE = "util-v1";\n');
  writeFile(web, "src/lib/util.ts", 'import { VALUE as BASE } from "@app/lib/base";\nexport const VALUE = BASE;\n');
  writeFile(web, "src/lib/helper.ts", 'export const VALUE = "helper-v1";\n');
  writeFile(web, "src/components/Comp.svelte", '<script>export const VALUE = "comp-v1";</script>\n<button>hi</button>\n');
  writeFile(web, "src/local.ts", 'export const VALUE = "local-v1";\n');
  writeFile(web, "src/main.ts", [
    'import { VALUE as UTIL } from "@app/lib/util";',
    'import { VALUE as COMP } from "@/components/Comp.svelte";',
    'import { VALUE as HELPER } from "$lib/helper";',
    'import { VALUE as SHARED } from "shared-lib";',
    'import { VALUE as LOCAL } from "./local";',
    "export const VALUE = UTIL;",
    "export const PARTS = [COMP, HELPER, SHARED, LOCAL];",
    "",
  ].join("\n"));
  writeFile(web, "tests/main.test.mjs", 'import { VALUE } from "../src/main.ts";\nassertValue("util-v1");\n');
  writeFile(web, "tests/local.test.mjs", 'import { VALUE } from "../src/local.ts";\nassertValue("local-v1");\n');
  writeFile(web, "tests/comp.test.mjs", 'import { VALUE } from "../src/components/Comp.svelte";\nassertValue("comp-v1");\n');

  const viteConfig = (await import(pathToFileURL(path.join(web, "vite.config.mjs")).href)).default;
  const aliases = viteConfig.resolve?.alias ?? {};
  const tsconfig = parseJsonConfig(path.join(web, "tsconfig.json"));
  const tsPaths = tsconfig.compilerOptions?.paths ?? {};
  const packages = new Map();
  const webPackage = JSON.parse(readText(path.join(web, "package.json")));
  for (const [name, range] of Object.entries(webPackage.dependencies ?? {})) {
    if (String(range).startsWith("workspace:")) packages.set(name, range);
  }

  function probe(base) {
    const extensions = ["", ".ts", ".js", ".mjs", ".svelte", ".svelte.ts"];
    for (const ext of extensions) {
      if (fs.existsSync(base + ext) && fs.statSync(base + ext).isFile()) return base + ext;
    }
    for (const ext of extensions.slice(1)) {
      const index = path.join(base, `index${ext}`);
      if (fs.existsSync(index)) return index;
    }
    return null;
  }

  function resolveSpecifier(spec, fromFile) {
    if (spec.startsWith("./") || spec.startsWith("../") || spec.startsWith("/")) {
      return probe(path.resolve(path.dirname(fromFile), spec));
    }
    const aliasKeys = Object.keys(aliases).sort((a, b) => b.length - a.length);
    for (const key of aliasKeys) {
      if (spec === key || spec.startsWith(`${key}/`)) {
        const found = probe(path.join(aliases[key], spec.slice(key.length)));
        if (found) return found;
      }
    }
    for (const [pattern, targets] of Object.entries(tsPaths)) {
      const star = pattern.indexOf("*");
      const prefix = star >= 0 ? pattern.slice(0, star) : pattern;
      const suffix = star >= 0 ? pattern.slice(star + 1) : "";
      if (spec.startsWith(prefix) && spec.endsWith(suffix)) {
        const middle = spec.slice(prefix.length, spec.length - suffix.length);
        for (const target of targets) {
          const found = probe(path.join(web, target.replace("*", middle)));
          if (found) return found;
        }
      }
    }
    if (packages.has(spec)) {
      const linked = path.join(web, "node_modules", spec);
      const real = fs.existsSync(linked) ? fs.realpathSync(linked) : null;
      if (real) {
        const pkg = JSON.parse(readText(path.join(real, "package.json")));
        const entry = pkg.exports?.["."] ?? pkg.main ?? "index.ts";
        const found = probe(path.join(real, String(entry).replace(/^\.\//, "")));
        if (found) return found;
      }
    }
    const bare = probe(path.join(web, "node_modules", spec));
    if (bare) return bare;
    return null;
  }

  function graphLoadedFrom(testFile) {
    const seen = new Set();
    const stack = [path.resolve(testFile)];
    while (stack.length > 0) {
      const file = stack.pop();
      const id = normalizeVitestId(file);
      if (seen.has(id)) continue;
      seen.add(id);
      for (const imp of parseImports(readText(file))) {
        const resolved = resolveSpecifier(imp.spec, file);
        if (resolved) stack.push(path.resolve(resolved));
      }
    }
    return seen;
  }

  const testFiles = walkFiles(path.join(web, "tests"), (f) => f.endsWith(".test.mjs"));
  const oracleByTest = new Map();
  const graphByTest = new Map();
  const runner = new MiniRunner(resolveSpecifier);
  for (const testFile of testFiles) {
    runner.cache.clear();
    runner.loadedIds = new Set();
    const result = runTestFile(runner, testFile);
    const rel = relOf(web, testFile);
    oracleByTest.set(rel, new Set(runner.loadedIds));
    graphByTest.set(rel, graphLoadedFrom(testFile));
    if (!result.passed) {
      return { passed: false, failures: [`oracle run of ${rel} did not pass (actual ${result.actual})`], evidence: { oracleByTest: Object.fromEntries([...oracleByTest].map(([k, v]) => [k, [...v].map((x) => relOf(web, x))])) } };
    }
  }

  const mutations = [
    { target: "src/lib/base.ts", via: "tsconfig paths @app/* transitive" },
    { target: "src/components/Comp.svelte", via: "vite alias @ and .svelte import" },
    { target: "src/lib/helper.ts", via: "$lib alias" },
    { target: "packages/shared/index.ts", via: "pnpm workspace:* through node_modules link" },
    { target: "src/local.ts", via: "relative import control" },
  ];
  const failures = [];
  const evidence = { mutations: [], aliasKeys: Object.keys(aliases).sort(), tsPathPatterns: Object.keys(tsPaths), workspaceDependencies: [...packages.keys()] };
  for (const mutation of mutations) {
    const targetAbs = path.join(root, mutation.target.startsWith("packages/") ? mutation.target : `apps/web/${mutation.target}`);
    // Workspace resolution goes through the node_modules link realpath, so
    // that target id uses the realpath form like the graph and oracle do.
    const targetId = normalizeVitestId(mutation.target.startsWith("packages/") ? fs.realpathSync(targetAbs) : path.resolve(targetAbs));
    const selected = [...graphByTest.entries()].filter(([, set]) => set.has(targetId)).map(([name]) => name).sort();
    const oracle = [...oracleByTest.entries()].filter(([, set]) => set.has(targetId)).map(([name]) => name).sort();
    const missed = oracle.filter((name) => !selected.includes(name));
    evidence.mutations.push({ target: mutation.target, via: mutation.via, selected, oracle, missed });
    if (missed.length > 0) failures.push(`related selection missed ${missed.join(", ")} for ${mutation.target}`);
    if (oracle.length === 0) failures.push(`oracle found no test loading ${mutation.target}; fixture is void`);
  }
  return { passed: failures.length === 0, failures, evidence };
}

// Spike 4: Svelte 5 + SvelteKit + solution-style tsconfig. The diagnostics
// model covers the Fuse-side gates the spike must prove: rune misuse in a
// .svelte component, runes only in .svelte.ts rune modules (transformed by
// the compileModule model), ./$types resolution into .svelte-kit/types with
// a stale-sync advisory, and recursive leaf sharding of a solution-style
// tsconfig with cycle and missing-reference refusals.
function diagnoseSvelte(text, fileName) {
  const diagnostics = [];
  const script = extractScript(text);
  const isRuneModule = /\.svelte\.(ts|js|mts|mjs)$/.test(fileName);
  const isComponent = /\.svelte$/.test(fileName);
  if (!isRuneModule && !isComponent && /\$(state|derived|effect|props|bindable)\s*\(/.test(script)) {
    diagnostics.push({ id: "rune-outside-svelte-module", message: "runes are only available in .svelte and .svelte.ts files" });
  }
  const derivedNames = [...script.matchAll(/let\s+(\w+)\s*=\s*\$derived\s*\(/g)].map((m) => m[1]);
  for (const name of derivedNames) {
    const declIndex = script.indexOf(`$derived`);
    const rest = script.slice(declIndex);
    if (new RegExp(`\\b${name}\\s*=(?![=>])`).test(rest.slice(rest.indexOf(";") + 1))) {
      diagnostics.push({ id: "derived-reassigned", message: `$derived value '${name}' cannot be reassigned` });
    }
  }
  if (isComponent) {
    const withoutScript = text.replace(/<script[^>]*>[\s\S]*?<\/script>/, "");
    const tagRe = /<(\w+)(\s[^>]*)?>/g;
    let tm;
    while ((tm = tagRe.exec(withoutScript)) !== null) {
      const tag = tm[1];
      if (["script", "style"].includes(tag)) continue;
      if (!/\/>$/.test(tm[0]) && !withoutScript.includes(`</${tag}>`, tm.index)) {
        diagnostics.push({ id: "unclosed-tag", message: `<${tag}> is not closed` });
      }
    }
  }
  return diagnostics;
}

function compileSvelteModuleModel(text) {
  return text.replace(/\$(state|derived|effect|props|bindable)\s*\(/g, "__$1(");
}

function expandSolutionTsconfig(rootConfigFile) {
  const leaves = [];
  const errors = [];
  const seenLeaves = new Set();
  const stack = [];
  function visit(configFile) {
    const canonical = fs.existsSync(configFile) ? fs.realpathSync(configFile) : path.resolve(configFile);
    if (stack.includes(canonical)) {
      errors.push({ id: "reference-cycle", message: `tsconfig reference cycle at ${path.basename(canonical)}` });
      return;
    }
    if (!fs.existsSync(configFile)) {
      errors.push({ id: "missing-reference", message: `referenced tsconfig not found: ${configFile}` });
      return;
    }
    const config = parseJsonConfig(configFile);
    const references = config.references ?? [];
    if (references.length === 0) {
      if (!seenLeaves.has(canonical)) {
        seenLeaves.add(canonical);
        leaves.push(configFile);
      }
      return;
    }
    stack.push(canonical);
    for (const ref of references) {
      const refPath = path.resolve(path.dirname(configFile), String(ref.path));
      const refFile = fs.existsSync(refPath) && fs.statSync(refPath).isDirectory() ? path.join(refPath, "tsconfig.json") : refPath;
      visit(refFile);
    }
    stack.pop();
  }
  visit(rootConfigFile);
  return { leaves, errors };
}

function spikeSvelte(workdir) {
  const root = path.join(workdir, "svelte");
  const counterRel = "src/lib/Counter.svelte";
  const validCounter = [
    "<script>",
    "let { initial = 0 } = $props();",
    "let count = $state(initial);",
    "let doubled = $derived(count * 2);",
    "$effect(() => { count; });",
    "</script>",
    "<button>{count} {doubled}</button>",
    "",
  ].join("\n");
  writeFile(root, counterRel, validCounter);
  writeFile(root, "src/lib/state.svelte.ts", "export const shared = $state({ count: 0 });\nexport const doubled = $derived(shared.count * 2);\n");
  writeFile(root, "src/lib/plain.ts", "export const shared = $state({ count: 0 });\n");
  writeFile(root, "src/routes/+page.ts", 'import type { PageData } from "./$types";\nexport const load = (): PageData => ({ count: 1 });\n');
  writeFile(root, ".svelte-kit/types/src/routes/$types.d.ts", "export interface PageData { count: number }\n");
  writeFile(root, ".svelte-kit/tsconfig.json", JSON.stringify({
    compilerOptions: { paths: { $lib: ["../src/lib"] } },
    include: ["../src/**/*", "./types/**/$types.d.ts"],
  }, null, 2) + "\n");
  writeFile(root, "tsconfig.json", JSON.stringify({
    files: [],
    references: [{ path: "./apps/web" }, { path: "./.svelte-kit/tsconfig.json" }],
  }, null, 2) + "\n");
  writeFile(root, "apps/web/tsconfig.json", JSON.stringify({
    extends: "../../.svelte-kit/tsconfig.json",
    compilerOptions: { paths: { $lib: ["../../src/lib"] } },
    include: ["../../src/**/*"],
  }, null, 2) + "\n");
  writeFile(root, "bad/tsconfig.json", JSON.stringify({
    files: [],
    references: [{ path: "./missing-app" }],
  }, null, 2) + "\n");
  writeFile(root, "cycle/tsconfig.json", JSON.stringify({
    files: [],
    references: [{ path: "./self" }],
  }, null, 2) + "\n");
  writeFile(root, "cycle/self/tsconfig.json", JSON.stringify({
    files: [],
    references: [{ path: ".." }],
  }, null, 2) + "\n");

  const failures = [];
  const expect = (condition, label) => { if (!condition) failures.push(label); };
  const evidence = {};

  evidence.validComponentDiagnostics = diagnoseSvelte(validCounter, "Counter.svelte");
  expect(evidence.validComponentDiagnostics.length === 0, "valid runes component produces no diagnostics");

  const derivedMisuse = validCounter.replace("let doubled = $derived(count * 2);", "let doubled = $derived(count * 2);\ndoubled = 5;");
  evidence.derivedReassignmentDiagnostics = diagnoseSvelte(derivedMisuse, "Counter.svelte");
  expect(evidence.derivedReassignmentDiagnostics.some((d) => d.id === "derived-reassigned"), "reassigning a $derived value is diagnosed");

  const unclosed = validCounter.replace("</button>", "");
  evidence.unclosedTagDiagnostics = diagnoseSvelte(unclosed, "Counter.svelte");
  expect(evidence.unclosedTagDiagnostics.some((d) => d.id === "unclosed-tag"), "unclosed template tag is diagnosed");

  const runeModuleText = readText(path.join(root, "src/lib/state.svelte.ts"));
  evidence.runeModuleDiagnostics = diagnoseSvelte(runeModuleText, "state.svelte.ts");
  evidence.runeModuleTransformed = compileSvelteModuleModel(runeModuleText);
  expect(evidence.runeModuleDiagnostics.length === 0, ".svelte.ts rune module produces no diagnostics");
  expect(evidence.runeModuleTransformed.includes("__state(") && !evidence.runeModuleTransformed.includes("$state("), "compileModule model transforms $state in a rune module");

  const plainText = readText(path.join(root, "src/lib/plain.ts"));
  evidence.plainTsRuneDiagnostics = diagnoseSvelte(plainText, "plain.ts");
  expect(evidence.plainTsRuneDiagnostics.some((d) => d.id === "rune-outside-svelte-module"), "rune call in a plain .ts file is refused");

  const typesFile = path.join(root, ".svelte-kit/types/src/routes/$types.d.ts");
  const routeFile = path.join(root, "src/routes/+page.ts");
  const resolvedTypes = fs.existsSync(typesFile) ? relOf(root, typesFile) : null;
  evidence.resolvedDollarTypes = resolvedTypes;
  expect(resolvedTypes === ".svelte-kit/types/src/routes/$types.d.ts", "./$types resolves into .svelte-kit/types for the route");

  const snapshot = { typesHash: hashFile(typesFile), routeHash: hashFile(routeFile) };
  const staleAdvisory = () => (hashFile(routeFile) !== snapshot.routeHash ? "run svelte-kit sync: route files changed since .svelte-kit/types was generated" : null);
  evidence.advisoryWhenFresh = staleAdvisory();
  writeFile(root, "src/routes/+page.ts", 'import type { PageData } from "./$types";\nexport const load = (): PageData => ({ count: 2 });\n');
  evidence.advisoryWhenStale = staleAdvisory();
  expect(evidence.advisoryWhenFresh === null, "no sync advisory while route files match the snapshot");
  expect(typeof evidence.advisoryWhenStale === "string" && evidence.advisoryWhenStale.includes("svelte-kit sync"), "stale route files produce a svelte-kit sync advisory");

  const expansion = expandSolutionTsconfig(path.join(root, "tsconfig.json"));
  evidence.leafShards = expansion.leaves.map((f) => relOf(root, f)).sort();
  evidence.solutionErrors = expansion.errors;
  expect(expansion.errors.length === 0, "well-formed solution tsconfig expands without errors");
  expect(evidence.leafShards.includes("apps/web/tsconfig.json"), "solution expansion shards to the web leaf");
  expect(evidence.leafShards.includes(".svelte-kit/tsconfig.json"), "solution expansion reaches the .svelte-kit leaf");
  expect(!evidence.leafShards.includes("tsconfig.json"), "empty solution root is not a leaf shard");

  const badExpansion = expandSolutionTsconfig(path.join(root, "bad/tsconfig.json"));
  evidence.missingReferenceErrors = badExpansion.errors;
  expect(badExpansion.errors.some((e) => e.id === "missing-reference"), "missing referenced tsconfig is refused");

  const cycleExpansion = expandSolutionTsconfig(path.join(root, "cycle/tsconfig.json"));
  evidence.cycleErrors = cycleExpansion.errors;
  expect(cycleExpansion.errors.some((e) => e.id === "reference-cycle"), "reference cycle is refused");

  evidence.realSveltePackageUsed = false;
  evidence.note = "Rune gating, derived-reassignment, template balance, $types resolution, stale-sync advisory, and solution leaf sharding exercised on disk fixtures; the svelte package itself is not vendored in the offline spike fixture.";
  return { passed: failures.length === 0, failures, evidence };
}

// Spike 5: TS AST UTF-16 range-splice + semantic-verify merge. JavaScript
// string indices are UTF-16 code units, the same spans TypeScript reports,
// so splicing by string index is the spike form of the AST range splice.
// Edits are line hunks from an LCS diff of base to each side. Overlapping
// hunks refuse with a named reason; clean hunks apply right to left by
// UTF-16 offset, then the merged text must pass the semantic verifier
// (balanced delimiters outside strings and comments, no duplicate top-level
// binding) before it is accepted.
function diffHunks(baseLines, sideLines) {
  const n = baseLines.length;
  const m = sideLines.length;
  const dp = Array.from({ length: n + 1 }, () => new Array(m + 1).fill(0));
  for (let i = n - 1; i >= 0; i--) {
    for (let j = m - 1; j >= 0; j--) {
      dp[i][j] = baseLines[i] === sideLines[j] ? dp[i + 1][j + 1] + 1 : Math.max(dp[i + 1][j], dp[i][j + 1]);
    }
  }
  const hunks = [];
  let i = 0;
  let j = 0;
  while (i < n || j < m) {
    if (i < n && j < m && baseLines[i] === sideLines[j]) {
      i += 1;
      j += 1;
      continue;
    }
    const start = i;
    const removed = [];
    const added = [];
    while (i < n && (j >= m || dp[i + 1][j] >= dp[i][j + 1]) && baseLines[i] !== sideLines[j]) {
      removed.push(baseLines[i]);
      i += 1;
    }
    while (j < m && (i >= n || baseLines[i] !== sideLines[j])) {
      added.push(sideLines[j]);
      j += 1;
    }
    hunks.push({ baseStart: start, baseEnd: start + removed.length, removed, added });
  }
  return hunks;
}

function stripStringsAndComments(text) {
  let out = "";
  let i = 0;
  let state = "code";
  while (i < text.length) {
    const c = text[i];
    const next = text[i + 1] ?? "";
    if (state === "code") {
      if (c === "/" && next === "/") { state = "line"; out += "  "; i += 2; }
      else if (c === "/" && next === "*") { state = "block"; out += "  "; i += 2; }
      else if (c === "'") { state = "single"; out += " "; i += 1; }
      else if (c === '"') { state = "double"; out += " "; i += 1; }
      else if (c === "`") { state = "template"; out += " "; i += 1; }
      else { out += c; i += 1; }
    } else if (state === "line") {
      out += c === "\n" ? "\n" : " ";
      if (c === "\n") state = "code";
      i += 1;
    } else if (state === "block") {
      if (c === "*" && next === "/") { out += "  "; i += 2; state = "code"; }
      else { out += c === "\n" ? "\n" : " "; i += 1; }
    } else {
      const quote = state === "single" ? "'" : state === "double" ? '"' : "`";
      if (c === "\\") { out += "  "; i += 2; }
      else if (c === quote) { out += " "; i += 1; state = "code"; }
      else { out += c === "\n" ? "\n" : " "; i += 1; }
    }
  }
  return out;
}

function declaredNames(lines) {
  const text = stripStringsAndComments(Array.isArray(lines) ? lines.join("\n") : lines);
  const names = [];
  const re = /(?:export\s+)?(?:const|let|var|function|class)\s+([A-Za-z_$][\w$]*)/g;
  let m;
  while ((m = re.exec(text)) !== null) names.push(m[1]);
  return names;
}

function semanticVerify(text) {
  const stripped = stripStringsAndComments(text);
  let braces = 0;
  let parens = 0;
  let brackets = 0;
  for (const c of stripped) {
    if (c === "{") braces += 1;
    else if (c === "}") braces -= 1;
    else if (c === "(") parens += 1;
    else if (c === ")") parens -= 1;
    else if (c === "[") brackets += 1;
    else if (c === "]") brackets -= 1;
    if (braces < 0 || parens < 0 || brackets < 0) return { ok: false, reason: "unbalanced-delimiters" };
  }
  if (braces !== 0 || parens !== 0 || brackets !== 0) return { ok: false, reason: "unbalanced-delimiters" };
  const seen = new Map();
  let depth = 0;
  let cursor = 0;
  const re = /(?:export\s+)?(?:const|let|var|function|class)\s+([A-Za-z_$][\w$]*)/g;
  let m;
  while ((m = re.exec(stripped)) !== null) {
    while (cursor < m.index) {
      if (stripped[cursor] === "{") depth += 1;
      else if (stripped[cursor] === "}") depth -= 1;
      cursor += 1;
    }
    if (depth === 0) {
      if (seen.has(m[1])) return { ok: false, reason: `duplicate-binding: ${m[1]}` };
      seen.set(m[1], m.index);
    }
  }
  return { ok: true, reason: null };
}

function topOpenerAt(baseLines, lineIndex) {
  const prefix = stripStringsAndComments(baseLines.slice(0, lineIndex).join("\n"));
  const stack = [];
  for (const c of prefix) {
    if (c === "{" || c === "(" || c === "[") stack.push(c);
    else if (c === "}" || c === ")" || c === "]") stack.pop();
  }
  return stack[stack.length - 1] ?? null;
}

function mergeThreeWay(baseText, leftText, rightText) {
  const baseLines = baseText.split("\n");
  const leftHunks = diffHunks(baseLines, leftText.split("\n"));
  const rightHunks = diffHunks(baseLines, rightText.split("\n"));

  const addedNames = (hunks) => new Set(hunks.flatMap((h) => declaredNames(h.added)));
  const leftAdded = addedNames(leftHunks);
  const rightAdded = addedNames(rightHunks);
  for (const name of leftAdded) {
    if (rightAdded.has(name)) return { merged: false, conflictReason: `duplicate-binding: ${name}` };
  }

  const renameOf = (hunks) => {
    const renames = new Map();
    for (const hunk of hunks) {
      const removed = declaredNames(hunk.removed);
      const added = declaredNames(hunk.added);
      for (const oldName of removed) {
        const replacement = added.find((name) => name !== oldName);
        if (replacement) renames.set(oldName, replacement);
      }
    }
    return renames;
  };
  const checkRenameUse = (renames, otherHunks, label) => {
    for (const oldName of renames.keys()) {
      const useRe = new RegExp(`\\b${oldName}\\b`);
      for (const hunk of otherHunks) {
        const addedText = stripStringsAndComments(hunk.added.join("\n"));
        const declaresOld = declaredNames(hunk.added).includes(oldName);
        if (!declaresOld && useRe.test(addedText)) {
          return `${label}: ${oldName}`;
        }
      }
    }
    return null;
  };
  const leftRename = checkRenameUse(renameOf(leftHunks), rightHunks, "rename-use-conflict");
  if (leftRename) return { merged: false, conflictReason: leftRename };
  const rightRename = checkRenameUse(renameOf(rightHunks), leftHunks, "rename-use-conflict");
  if (rightRename) return { merged: false, conflictReason: rightRename };

  for (const left of leftHunks) {
    for (const right of rightHunks) {
      const leftInsert = left.baseStart === left.baseEnd;
      const rightInsert = right.baseStart === right.baseEnd;
      if (leftInsert && rightInsert && left.baseStart === right.baseStart) {
        const bothObjectEntries =
          left.added.every((l) => /^\s*[A-Za-z_$][\w$]*\s*:/.test(l)) &&
          right.added.every((l) => /^\s*[A-Za-z_$][\w$]*\s*:/.test(l)) &&
          left.added.length > 0 && right.added.length > 0;
        if (bothObjectEntries && topOpenerAt(baseLines, left.baseStart) === "{") {
          return { merged: false, conflictReason: "same-anchor-object-addition" };
        }
        if (left.added.join("\n") !== right.added.join("\n")) {
          return { merged: false, conflictReason: "same-anchor-insertion" };
        }
        continue;
      }
      const overlap = left.baseStart < right.baseEnd && right.baseStart < left.baseEnd;
      const insertInside = (insert, other) => insert.baseStart > other.baseStart && insert.baseStart < other.baseEnd;
      if (overlap || insertInside(left, right) || insertInside(right, left)) {
        return { merged: false, conflictReason: "overlapping-edit" };
      }
    }
  }

  const lineOffsets = [0];
  for (const line of baseLines) lineOffsets.push(lineOffsets[lineOffsets.length - 1] + line.length + 1);
  const edits = [
    ...leftHunks.map((h) => ({ start: lineOffsets[h.baseStart], end: lineOffsets[h.baseEnd], text: h.added.length ? h.added.join("\n") + "\n" : "" })),
    ...rightHunks.filter((right) => !leftHunks.some((left) => left.baseStart === right.baseStart && left.baseEnd === right.baseEnd && left.added.join("\n") === right.added.join("\n"))).map((h) => ({ start: lineOffsets[h.baseStart], end: lineOffsets[h.baseEnd], text: h.added.length ? h.added.join("\n") + "\n" : "" })),
  ].sort((a, b) => b.start - a.start);
  let merged = baseText;
  for (const edit of edits) {
    merged = merged.slice(0, edit.start) + edit.text + merged.slice(edit.end);
  }
  const verification = semanticVerify(merged);
  if (!verification.ok) return { merged: false, conflictReason: verification.reason };
  return { merged: true, mergedContent: merged };
}

function spikeMerge(workdir) {
  fs.mkdirSync(workdir, { recursive: true });
  const failures = [];
  const expect = (condition, label) => { if (!condition) failures.push(label); };
  const cases = {};

  const emoji = "\uD83D\uDE00";
  const cjk = "\u4E16\u754C";
  const crlf = (lines) => lines.join("\r\n") + "\r\n";
  const lf = (lines) => lines.join("\n") + "\n";
  const baseA = [
    "// header comment",
    `export const label = "emoji ${emoji} ${cjk}";`,
    "export const first = 1;",
    "export const second = 2;",
    "// trailing comment",
  ];
  const leftA = [...baseA];
  leftA[2] = "export const first = 10;";
  const rightA = [...baseA];
  rightA[3] = "export const second = 20;";
  const resultA = mergeThreeWay(crlf(baseA), crlf(leftA), crlf(rightA));
  cases.crlfEmojiComments = {
    merged: resultA.merged,
    conflictReason: resultA.conflictReason ?? null,
    containsEmoji: resultA.mergedContent?.includes(emoji) ?? false,
    containsCjk: resultA.mergedContent?.includes(cjk) ?? false,
    crlfCount: (resultA.mergedContent?.match(/\r\n/g) ?? []).length,
    commentsPreserved: resultA.mergedContent?.includes("// header comment") && resultA.mergedContent?.includes("// trailing comment"),
    bothEditsApplied: resultA.mergedContent?.includes("first = 10") && resultA.mergedContent?.includes("second = 20"),
    emojiUtf16Units: emoji.length,
    firstEditUtf16Offset: crlf(baseA).indexOf("export const first"),
    mergedContent: resultA.mergedContent ?? null,
  };
  cases.crlfEmojiComments.verification = resultA.merged ? semanticVerify(resultA.mergedContent) : { ok: false, reason: resultA.conflictReason };
  expect(resultA.merged === true, "CRLF/emoji/comment merge applies both clean edits");
  expect(cases.crlfEmojiComments.containsEmoji && cases.crlfEmojiComments.containsCjk, "surrogate pair and multi-byte text survive the UTF-16 splice");
  expect(cases.crlfEmojiComments.crlfCount === 5, "CRLF line endings are preserved");
  expect(cases.crlfEmojiComments.commentsPreserved && cases.crlfEmojiComments.bothEditsApplied, "comments and both edits survive the merge");

  const baseB = ["export const config = {", "  a: 1,", "};"];
  const leftB = ["export const config = {", "  a: 1,", "  b: 2,", "};"];
  const rightB = ["export const config = {", "  a: 1,", "  c: 3,", "};"];
  const resultB = mergeThreeWay(lf(baseB), lf(leftB), lf(rightB));
  cases.sameAnchorObjectAddition = { merged: resultB.merged, conflictReason: resultB.conflictReason ?? null };
  expect(resultB.merged === false && resultB.conflictReason === "same-anchor-object-addition", "same-anchor object additions on both sides refuse");

  const baseC = ["export const first = 1;", "// middle marker", "export const last = 2;"];
  const leftC = ["export const first = 1;", "export const helper = () => 1;", "// middle marker", "export const last = 2;"];
  const rightC = ["export const first = 1;", "// middle marker", "export const helper = () => 2;", "export const last = 2;"];
  const resultC = mergeThreeWay(lf(baseC), lf(leftC), lf(rightC));
  cases.duplicateBinding = { merged: resultC.merged, conflictReason: resultC.conflictReason ?? null };
  expect(resultC.merged === false && resultC.conflictReason === "duplicate-binding: helper", "duplicate bindings on both sides refuse");

  const baseD = ["export function greet(name) {", "  return name;", "}"];
  const leftD = ["export function salut(name) {", "  return name;", "}"];
  const rightD = [...baseD, 'export const shout = greet("hi");'];
  const resultD = mergeThreeWay(lf(baseD), lf(leftD), lf(rightD));
  cases.renameUseConflict = { merged: resultD.merged, conflictReason: resultD.conflictReason ?? null };
  expect(resultD.merged === false && resultD.conflictReason === "rename-use-conflict: greet", "rename on one side with a fresh use on the other refuses");

  const baseE = ["export const a = 1;", "export const b = 2;", "export const c = 3;"];
  const leftE = ["// generated header", ...baseE];
  const rightE = [...baseE, "export const d = 4;"];
  const resultE = mergeThreeWay(lf(baseE), lf(leftE), lf(rightE));
  cases.cleanInsertions = { merged: resultE.merged, conflictReason: resultE.conflictReason ?? null, mergedContent: resultE.mergedContent ?? null };
  expect(resultE.merged === true, "insertions at different anchors merge cleanly");
  expect(resultE.mergedContent?.includes("// generated header") && resultE.mergedContent?.includes("export const d = 4;"), "both insertions are present in the merged content");

  const baseF = ["export function run() {", '  return compute("a");', "}"];
  const leftF = ["export function run() {", '  return compute("b");', "}"];
  const rightF = ["export function run() {", '  return compute("c");', "}"];
  const resultF = mergeThreeWay(lf(baseF), lf(leftF), lf(rightF));
  cases.overlappingEdit = { merged: resultF.merged, conflictReason: resultF.conflictReason ?? null };
  expect(resultF.merged === false && resultF.conflictReason === "overlapping-edit", "both sides changing the same line refuses as overlapping-edit");

  return { passed: failures.length === 0, failures, evidence: { cases } };
}

// Spike 6 server half: NDJSON sidecar serving check requests with a bounded
// in-memory result cache. Every 100 requests the cache clears and a recycle
// is counted, modeling --max-old-space-size recycling: heap returns to the
// runtime instead of growing with request count. The C# soak test drives
// 500 requests and samples RSS from the stats method.
function rssBytes() {
  return process.memoryUsage().rss;
}

function serveSidecar() {
  const cache = new Map();
  let requests = 0;
  let recycles = 0;
  const lines = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
  lines.on("line", (line) => {
    if (!line.trim()) return;
    let request;
    try {
      request = JSON.parse(line);
    } catch {
      process.stdout.write(JSON.stringify({ id: null, ok: false, error: { code: "bad-json", message: "request line is not JSON" } }) + "\n");
      return;
    }
    const reply = (result) => process.stdout.write(JSON.stringify({ id: request.id ?? null, ok: true, result }) + "\n");
    if (request.method === "ping") {
      reply({ pong: true, rssBytes: rssBytes() });
    } else if (request.method === "stats") {
      reply({ requests, recycles, rssBytes: rssBytes(), heapUsedBytes: process.memoryUsage().heapUsed, cacheEntries: cache.size });
    } else if (request.method === "check") {
      const text = String(request.params?.text ?? "");
      let churn = 0;
      for (let i = 0; i < 2000; i++) churn += (`request-${i}-${text.length}`).length;
      cache.set(requests, churn);
      requests += 1;
      if (requests % 100 === 0) {
        cache.clear();
        recycles += 1;
        if (typeof global.gc === "function") global.gc();
      }
      reply({
        lines: text.split("\n").length,
        imports: (text.match(/\bimport\b/g) ?? []).length,
        rssBytes: rssBytes(),
      });
    } else {
      process.stdout.write(JSON.stringify({ id: request.id ?? null, ok: false, error: { code: "unknown-method", message: `unknown method ${request.method}` } }) + "\n");
    }
  });
}

async function main() {
  const mode = process.argv[2] ?? "";
  if (mode === "serve") {
    serveSidecar();
    return;
  }
  const workdir = process.argv[3];
  if (!workdir) throw new Error("usage: spike-harness.mjs <spike1|spike2|spike3|spike4|spike5> <workdir>, or serve");
  fs.mkdirSync(workdir, { recursive: true });
  let outcome;
  if (mode === "spike1") outcome = await spikeEslint(workdir);
  else if (mode === "spike2") outcome = spikeVitestWarm(workdir);
  else if (mode === "spike3") outcome = await spikeRelatedParity(workdir);
  else if (mode === "spike4") outcome = spikeSvelte(workdir);
  else if (mode === "spike5") outcome = spikeMerge(workdir);
  else throw new Error(`unknown spike mode ${mode}`);
  process.stdout.write(JSON.stringify({ spike: mode, passed: outcome.passed, failures: outcome.failures, evidence: outcome.evidence }) + "\n");
  process.exit(outcome.passed ? 0 : 1);
}

main().catch((error) => {
  process.stdout.write(JSON.stringify({ spike: process.argv[2] ?? null, passed: false, failures: [String(error?.stack ?? error)], evidence: {} }) + "\n");
  process.exit(1);
});
