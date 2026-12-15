// Consumer TypeScript AST scanner and UTF-16 range-splice three-way merger.
//
// Exports used by frontend-worker.mjs and by tests:
//   scanSource(filePath, content, ts?)        imports/exports/contract/generated scan
//   semanticVerify(filePath, text, ts?)       syntax + duplicate-binding verification
//   mergeThreeWay(filePath, base, left, right, ts?)  range-splice merge with refusal reasons
//   expandLeafTsconfigs(rootConfigPath)       solution-style tsconfig leaf expansion
//   parseJsonc(text)                          comment- and trailing-comma-tolerant JSON
//
// When the consumer `typescript` package is supplied (the frontend worker loads
// it), parsing uses ts.createSourceFile with native UTF-16 spans. No native
// parser binary is vendored. An installed consumer `oxc-parser` package is
// accepted as a fast path when present (see tryLoadOxcParser in the worker is
// not needed here: this module only uses `ts` when the caller passes it, and
// otherwise falls back to a string-aware text scan with the same semantics for
// the shapes Fuse reports).
//
// Merge conflict reasons are stable strings:
//   duplicate-binding: <name>
//   rename-use-conflict: <name>
//   same-anchor-object-addition
//   same-anchor-insertion
//   overlapping-edit
//   syntax-error: <detail>
//   unbalanced-delimiters

import * as fs from "node:fs";
import * as path from "node:path";

export function toForwardSlash(p) {
  return String(p).replace(/\\/g, "/");
}

export function countLines(text) {
  const value = String(text ?? "");
  if (value.length === 0) return 0;
  const parts = value.split(/\r\n|\r|\n/);
  return value.endsWith("\n") || value.endsWith("\r") ? parts.length - 1 : parts.length;
}

// Splits text into lines without terminators plus the separator before each
// following line, so UTF-16 offsets can be rebuilt exactly. JavaScript string
// indices are UTF-16 code units, the same units TypeScript spans use, so
// surrogate pairs need no conversion.
export function splitLines(text) {
  const value = String(text ?? "");
  const lines = [];
  const separators = [];
  let start = 0;
  for (let i = 0; i < value.length; i++) {
    if (value[i] === "\r" || value[i] === "\n") {
      const width = value[i] === "\r" && value[i + 1] === "\n" ? 2 : 1;
      lines.push(value.slice(start, i));
      separators.push(value.slice(i, i + width));
      i += width - 1;
      start = i + 1;
    }
  }
  lines.push(value.slice(start));
  return { lines, separators };
}

function dominantEol(text) {
  const match = /\r\n|\n|\r/.exec(String(text ?? ""));
  return match ? match[0] : "\n";
}

// Replaces comments and string/template contents with spaces, preserving
// length and newlines so offsets stay aligned with the original text.
export function stripCommentsAndStrings(text) {
  const source = String(text ?? "");
  let out = "";
  let i = 0;
  let state = "code";
  while (i < source.length) {
    const c = source[i];
    const next = source[i + 1] ?? "";
    if (state === "code") {
      if (c === "/" && next === "/") { state = "line"; out += "  "; i += 2; }
      else if (c === "/" && next === "*") { state = "block"; out += "  "; i += 2; }
      else if (c === "'") { state = "single"; out += " "; i += 1; }
      else if (c === '"') { state = "double"; out += " "; i += 1; }
      else if (c === "`") { state = "template"; out += " "; i += 1; }
      else { out += c; i += 1; }
    } else if (state === "line") {
      out += c === "\n" || c === "\r" ? c : " ";
      if (c === "\n" || c === "\r") state = "code";
      i += 1;
    } else if (state === "block") {
      if (c === "*" && next === "/") { out += "  "; i += 2; state = "code"; }
      else { out += c === "\n" || c === "\r" ? c : " "; i += 1; }
    } else {
      const quote = state === "single" ? "'" : state === "double" ? '"' : "`";
      if (c === "\\") { out += "  "; i += 2; }
      else if (quote === "`" && c === "$" && next === "{") { out += "  "; i += 2; }
      else if (c === quote) { out += " "; i += 1; state = "code"; }
      else { out += c === "\n" || c === "\r" ? c : " "; i += 1; }
    }
  }
  return out;
}

// Removes comments only, preserving string contents (for module specifiers).
export function stripComments(text) {
  const source = String(text ?? "");
  let out = "";
  let i = 0;
  let state = "code";
  while (i < source.length) {
    const c = source[i];
    const next = source[i + 1] ?? "";
    if (state === "code") {
      if (c === "/" && next === "/") { state = "line"; out += "  "; i += 2; }
      else if (c === "/" && next === "*") { state = "block"; out += "  "; i += 2; }
      else if (c === "'") { state = "single"; out += c; i += 1; }
      else if (c === '"') { state = "double"; out += c; i += 1; }
      else if (c === "`") { state = "template"; out += c; i += 1; }
      else { out += c; i += 1; }
    } else if (state === "line") {
      out += c === "\n" || c === "\r" ? c : " ";
      if (c === "\n" || c === "\r") state = "code";
      i += 1;
    } else if (state === "block") {
      if (c === "*" && next === "/") { out += "  "; i += 2; state = "code"; }
      else { out += c === "\n" || c === "\r" ? c : " "; i += 1; }
    } else {
      const quote = state === "single" ? "'" : state === "double" ? '"' : "`";
      out += c;
      if (c === "\\") { out += source[i + 1] ?? ""; i += 2; }
      else if (c === quote) { i += 1; state = "code"; }
      else i += 1;
    }
  }
  return out;
}

export function parseJsonc(text) {
  const raw = String(text ?? "");
  const withoutComments = stripComments(raw);
  const noTrailingCommas = withoutComments.replace(/,(\s*[}\]])/g, "$1");
  return JSON.parse(noTrailingCommas);
}

export function extractSvelteScripts(text) {
  const source = String(text ?? "");
  const scripts = [];
  const re = /<script\b[^>]*>([\s\S]*?)<\/script>/gi;
  let match;
  while ((match = re.exec(source)) !== null) {
    const openEnd = source.indexOf(">", match.index) + 1;
    scripts.push({
      content: match[1],
      start: openEnd,
      end: openEnd + match[1].length,
      module: /\bmodule\b/.test(match[0].slice(0, match[0].indexOf(">"))),
      attrs: match[0].slice(0, match[0].indexOf(">") + 1),
    });
  }
  return scripts;
}

export function isSvelteFile(filePath) {
  return /\.svelte$/i.test(String(filePath ?? ""));
}

export function isSvelteModuleFile(filePath) {
  return /\.svelte\.(ts|js|mts|mjs|cts|cjs)$/i.test(String(filePath ?? ""));
}

function scriptTextForScan(filePath, content) {
  if (!isSvelteFile(filePath)) return String(content ?? "");
  const scripts = extractSvelteScripts(content);
  if (scripts.length === 0) return "";
  return scripts.map((s) => s.content).join("\n");
}

// ---------------------------------------------------------------------------
// Generated-client and contract detection
// ---------------------------------------------------------------------------

const GENERATOR_PATTERNS = [
  [/openapi-typescript/i, "openapi-typescript"],
  [/@orval|generated by orval|orval/i, "orval"],
  [/hey-api|@hey-api\/openapi-ts/i, "hey-api"],
  [/nswag/i, "nswag"],
  [/openapi-generator/i, "openapi-generator"],
  [/swagger-codegen/i, "swagger-codegen"],
  [/microsoft kiota|kiota/i, "kiota"],
];

const GENERATED_MARKERS = [
  /code\s+generated[^.]*do not edit/i,
  /@generated\b/,
  /auto-generated/i,
  /generated by/i,
  /do not edit[^\n]*generated/i,
];

export function detectGeneratedClient(filePath, content) {
  const head = String(content ?? "").slice(0, 6000);
  let hint = null;
  for (const [pattern, name] of GENERATOR_PATTERNS) {
    if (pattern.test(head)) { hint = name; break; }
  }
  const headerHit = GENERATED_MARKERS.some((p) => p.test(head));
  const forward = toForwardSlash(filePath ?? "");
  const pathHit =
    /(^|\/)generated(-clients?)?(\/|$)/.test(forward) ||
    /clients?\/generated(\/|$)/.test(forward) ||
    /\.generated\./.test(forward) ||
    /(^|\/)gen(\/|$)/.test(forward);
  return {
    isGeneratedClient: headerHit || pathHit || hint !== null,
    clientGeneratorHint: hint,
  };
}

function decideDeclaresContract(filePath, info) {
  if (info.exportedTypeNames.some((n) => /(Request|Response|Dto|DTO|Payload|Contract|Schema)$/.test(n))) return true;
  if (info.isBarrel) return true;
  const forward = toForwardSlash(filePath ?? "");
  const base = forward.split("/").pop() ?? "";
  if (/(^|\/)(contracts?|dto|api-contract)(\/|$)/i.test(forward)) return true;
  if (/contract/i.test(base)) return true;
  return false;
}

// ---------------------------------------------------------------------------
// scanSource
// ---------------------------------------------------------------------------

function bindingNames(nameNode, ts) {
  const names = [];
  if (!nameNode) return names;
  if (ts) {
    if (ts.isIdentifier(nameNode)) names.push(nameNode.text);
    else if (ts.isObjectBindingPattern(nameNode) || ts.isArrayBindingPattern(nameNode)) {
      for (const el of nameNode.elements) {
        if (ts.isBindingElement(el)) names.push(...bindingNames(el.name, ts));
      }
    }
  } else if (nameNode && typeof nameNode === "string") {
    names.push(nameNode);
  }
  return names;
}

function scanWithTs(ts, filePath, content) {
  const text = scriptTextForScan(filePath, content);
  const kind = ts.ScriptKind.TS;
  const sourceFile = ts.createSourceFile(String(filePath), text, ts.ScriptTarget.Latest, true, kind);
  const imports = [];
  const exportsList = [];
  const exportedTypeNames = [];
  let reexportCount = 0;
  let valueDeclarationCount = 0;
  const seenImports = new Set();
  const seenExports = new Set();
  const addImport = (spec) => {
    if (typeof spec === "string" && spec.length > 0 && !seenImports.has(spec)) {
      seenImports.add(spec);
      imports.push(spec);
    }
  };
  const addExport = (name) => {
    if (typeof name === "string" && name.length > 0 && !seenExports.has(name)) {
      seenExports.add(name);
      exportsList.push(name);
    }
  };
  const isExported = (node) =>
    Array.isArray(node.modifiers) && node.modifiers.some((m) => m.kind === ts.SyntaxKind.ExportKeyword);

  for (const node of sourceFile.statements) {
    if (ts.isImportDeclaration(node)) {
      addImport(node.moduleSpecifier?.text);
    } else if (ts.isExportDeclaration(node)) {
      if (node.moduleSpecifier) {
        addImport(node.moduleSpecifier.text);
        reexportCount += 1;
      }
      const clause = node.exportClause;
      if (clause && ts.isNamedExports(clause)) {
        for (const el of clause.elements) addExport(el.name.text);
      } else if (clause && ts.isNamespaceExport(clause)) {
        addExport(clause.name.text);
      }
    } else if (ts.isExportAssignment(node)) {
      addExport("default");
    } else if (ts.isVariableStatement(node)) {
      const exported = isExported(node);
      valueDeclarationCount += 1;
      for (const decl of node.declarationList.declarations) {
        for (const name of bindingNames(decl.name, ts)) {
          if (exported) addExport(name);
        }
      }
    } else if (
      ts.isFunctionDeclaration(node) || ts.isClassDeclaration(node) ||
      ts.isInterfaceDeclaration(node) || ts.isTypeAliasDeclaration(node) ||
      ts.isEnumDeclaration(node)
    ) {
      if (!ts.isFunctionDeclaration(node)) valueDeclarationCount += 1;
      if (isExported(node) && node.name) {
        addExport(node.name.text);
        if (ts.isInterfaceDeclaration(node) || ts.isTypeAliasDeclaration(node) || ts.isEnumDeclaration(node)) {
          exportedTypeNames.push(node.name.text);
        }
      }
    }
  }
  // Dynamic import() calls anywhere in the file are graph edges too.
  const visit = (node) => {
    if (ts.isCallExpression(node) && node.expression.kind === ts.SyntaxKind.ImportKeyword) {
      const arg = node.arguments[0];
      if (arg && ts.isStringLiteral(arg)) addImport(arg.text);
    }
    ts.forEachChild(node, visit);
  };
  visit(sourceFile);

  const isBarrel = reexportCount > 0 && valueDeclarationCount === 0;
  return {
    imports,
    exports: exportsList,
    exportedTypeNames,
    isBarrel,
  };
}

function scanFallback(filePath, content) {
  const text = scriptTextForScan(filePath, content);
  const declaredText = stripCommentsAndStrings(text);
  const importText = stripComments(text);
  const imports = [];
  const seenImports = new Set();
  const addImport = (spec) => {
    if (spec && !seenImports.has(spec)) { seenImports.add(spec); imports.push(spec); }
  };
  const importRe = /\bimport\s+(?:type\s+)?(?:[\s\S]*?\sfrom\s+)?["']([^"']+)["']/g;
  let m;
  while ((m = importRe.exec(importText)) !== null) addImport(m[1]);
  const exportFromRe = /\bexport\s+(?:type\s+)?(?:\{[^}]*\}|\*)\s+from\s+["']([^"']+)["']/g;
  while ((m = exportFromRe.exec(importText)) !== null) addImport(m[1]);
  const dynRe = /\bimport\s*\(\s*["']([^"']+)["']\s*\)/g;
  while ((m = dynRe.exec(importText)) !== null) addImport(m[1]);

  const exportsList = [];
  const exportedTypeNames = [];
  const seenExports = new Set();
  const addExport = (name, isType = false) => {
    if (!name || seenExports.has(name)) return;
    seenExports.add(name);
    exportsList.push(name);
    if (isType) exportedTypeNames.push(name);
  };
  const declRe = /\bexport\s+(?:declare\s+)?(const|let|var|function|class|interface|type|enum|abstract\s+class)\s+([A-Za-z_$][\w$]*)/g;
  while ((m = declRe.exec(declaredText)) !== null) {
    addExport(m[2], m[1] === "interface" || m[1] === "type" || m[1] === "enum");
  }
  const braceRe = /\bexport\s+(?:type\s+)?\{([^}]*)\}/g;
  while ((m = braceRe.exec(declaredText)) !== null) {
    for (const part of m[1].split(",")) {
      const trimmed = part.trim().replace(/^type\s+/, "");
      if (!trimmed) continue;
      const asParts = trimmed.split(/\s+as\s+/);
      addExport((asParts[1] ?? asParts[0]).trim());
    }
  }
  if (/\bexport\s+default\b/.test(declaredText)) addExport("default");
  const isBarrel = /\bexport\s+(?:type\s+)?(?:\{[^}]*\}|\*)\s+from\s+["']/.test(importText) &&
    !/\bexport\s+(?:const|let|var|function|class|interface|type|enum)\s+[A-Za-z_$]/.test(declaredText);
  return { imports, exports: exportsList, exportedTypeNames, isBarrel };
}

export function scanSource(filePath, content, ts = null) {
  const text = String(content ?? "");
  let scanned;
  if (ts && typeof ts.createSourceFile === "function") {
    try {
      scanned = scanWithTs(ts, filePath, text);
    } catch {
      scanned = scanFallback(filePath, text);
    }
  } else {
    scanned = scanFallback(filePath, text);
  }
  const generated = detectGeneratedClient(filePath, text);
  return {
    path: toForwardSlash(filePath ?? ""),
    imports: scanned.imports,
    exports: scanned.exports,
    declaresContract: decideDeclaresContract(filePath, scanned),
    lineCount: countLines(text),
    isGeneratedClient: generated.isGeneratedClient,
    clientGeneratorHint: generated.clientGeneratorHint,
  };
}

// ---------------------------------------------------------------------------
// semanticVerify
// ---------------------------------------------------------------------------

function topLevelValueNamesWithTs(ts, sourceFile) {
  const seen = new Map();
  for (const node of sourceFile.statements) {
    const names = [];
    if (ts.isVariableStatement(node)) {
      for (const decl of node.declarationList.declarations) names.push(...bindingNames(decl.name, ts));
    } else if (
      (ts.isFunctionDeclaration(node) || ts.isClassDeclaration(node)) && node.name
    ) {
      names.push(node.name.text);
    } else if (ts.isImportDeclaration(node) && node.importClause) {
      const clause = node.importClause;
      if (clause.name) names.push(clause.name.text);
      const named = clause.namedBindings;
      if (named && ts.isNamedImports(named)) {
        for (const el of named.elements) names.push(el.name.text);
      } else if (named && ts.isNamespaceImport(named)) {
        names.push(named.name.text);
      }
    }
    for (const name of names) {
      if (seen.has(name)) return `duplicate-binding: ${name}`;
      seen.set(name, true);
    }
  }
  return null;
}

function verifyOneText(filePath, text, ts) {
  if (ts && typeof ts.createSourceFile === "function") {
    try {
      const kind = isSvelteFile(filePath) ? ts.ScriptKind.TSX : ts.ScriptKind.TS;
      const sourceFile = ts.createSourceFile(String(filePath), text, ts.ScriptTarget.Latest, true, kind);
      const parseDiagnostics = sourceFile.parseDiagnostics ?? [];
      if (parseDiagnostics.length > 0) {
        const first = parseDiagnostics[0];
        const message = first.messageText?.messageText ?? "syntax error";
        return { ok: false, reason: `syntax-error: ${String(message).split("\n")[0]}` };
      }
      const dup = topLevelValueNamesWithTs(ts, sourceFile);
      if (dup) return { ok: false, reason: dup };
      return { ok: true, reason: null };
    } catch {
      // Fall through to the text verifier.
    }
  }
  const stripped = stripCommentsAndStrings(text);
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
  const seen = new Set();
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
      seen.add(m[1]);
    }
  }
  return { ok: true, reason: null };
}

export function semanticVerify(filePath, text, ts = null) {
  const value = String(text ?? "");
  if (isSvelteFile(filePath)) {
    const scripts = extractSvelteScripts(value);
    if (scripts.length === 0) return { ok: true, reason: null };
    for (const script of scripts) {
      const result = verifyOneText(filePath, script.content, ts);
      if (!result.ok) return result;
    }
    return { ok: true, reason: null };
  }
  return verifyOneText(filePath, value, ts);
}

// ---------------------------------------------------------------------------
// mergeThreeWay: line-hunk diff, conflict rules, UTF-16 range splice
// ---------------------------------------------------------------------------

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
    if (i < n && j < m && baseLines[i] === sideLines[j]) { i += 1; j += 1; continue; }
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

function declaredNames(lines) {
  const text = stripCommentsAndStrings(Array.isArray(lines) ? lines.join("\n") : String(lines ?? ""));
  const names = [];
  const re = /(?:export\s+)?(?:const|let|var|function|class)\s+([A-Za-z_$][\w$]*)/g;
  let m;
  while ((m = re.exec(text)) !== null) names.push(m[1]);
  return names;
}

function topOpenerAt(baseLines, lineIndex) {
  const prefix = stripCommentsAndStrings(baseLines.slice(0, lineIndex).join("\n"));
  const stack = [];
  for (const c of prefix) {
    if (c === "{" || c === "(" || c === "[") stack.push(c);
    else if (c === "}" || c === ")" || c === "]") stack.pop();
  }
  return stack[stack.length - 1] ?? null;
}

export function mergeThreeWay(filePath, baseText, leftText, rightText, ts = null) {
  const base = String(baseText ?? "");
  const left = String(leftText ?? "");
  const right = String(rightText ?? "");
  if (left === right) {
    const check = semanticVerify(filePath, left, ts);
    if (!check.ok) return { merged: false, mergedContent: null, conflictReason: check.reason };
    return { merged: true, mergedContent: left, conflictReason: null };
  }

  const eol = dominantEol(base);
  const baseLines = splitLines(base).lines;
  const leftHunks = diffHunks(baseLines, splitLines(left).lines);
  const rightHunks = diffHunks(baseLines, splitLines(right).lines);

  const addedNames = (hunks) => new Set(hunks.flatMap((h) => declaredNames(h.added)));
  const leftAdded = addedNames(leftHunks);
  const rightAdded = addedNames(rightHunks);
  for (const name of leftAdded) {
    if (rightAdded.has(name)) {
      return { merged: false, mergedContent: null, conflictReason: `duplicate-binding: ${name}` };
    }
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
  const checkRenameUse = (renames, otherHunks) => {
    for (const oldName of renames.keys()) {
      const useRe = new RegExp(`\\b${oldName.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}\\b`);
      for (const hunk of otherHunks) {
        const addedText = stripCommentsAndStrings(hunk.added.join("\n"));
        const declaresOld = declaredNames(hunk.added).includes(oldName);
        if (!declaresOld && useRe.test(addedText)) return `rename-use-conflict: ${oldName}`;
      }
    }
    return null;
  };
  const leftRename = checkRenameUse(renameOf(leftHunks), rightHunks);
  if (leftRename) return { merged: false, mergedContent: null, conflictReason: leftRename };
  const rightRename = checkRenameUse(renameOf(rightHunks), leftHunks);
  if (rightRename) return { merged: false, mergedContent: null, conflictReason: rightRename };

  const sameHunk = (a, b) =>
    a.baseStart === b.baseStart && a.baseEnd === b.baseEnd && a.added.join("\n") === b.added.join("\n");

  for (const leftHunk of leftHunks) {
    for (const rightHunk of rightHunks) {
      const leftInsert = leftHunk.baseStart === leftHunk.baseEnd;
      const rightInsert = rightHunk.baseStart === rightHunk.baseEnd;
      if (leftInsert && rightInsert && leftHunk.baseStart === rightHunk.baseStart) {
        if (sameHunk(leftHunk, rightHunk)) continue;
        const bothObjectEntries =
          leftHunk.added.length > 0 && rightHunk.added.length > 0 &&
          leftHunk.added.every((l) => /^\s*[A-Za-z_$][\w$]*\s*:/.test(l)) &&
          rightHunk.added.every((l) => /^\s*[A-Za-z_$][\w$]*\s*:/.test(l));
        if (bothObjectEntries && topOpenerAt(baseLines, leftHunk.baseStart) === "{") {
          return { merged: false, mergedContent: null, conflictReason: "same-anchor-object-addition" };
        }
        return { merged: false, mergedContent: null, conflictReason: "same-anchor-insertion" };
      }
      const overlap = leftHunk.baseStart < rightHunk.baseEnd && rightHunk.baseStart < leftHunk.baseEnd;
      const insertInside = (insert, other) => insert.baseStart > other.baseStart && insert.baseStart < other.baseEnd;
      if (overlap || insertInside(leftHunk, rightHunk) || insertInside(rightHunk, leftHunk)) {
        return { merged: false, mergedContent: null, conflictReason: "overlapping-edit" };
      }
    }
  }

  const baseSplit = splitLines(base);
  const lineOffsets = [0];
  for (let idx = 0; idx < baseSplit.lines.length; idx++) {
    const sep = baseSplit.separators[idx] ?? "";
    lineOffsets.push(lineOffsets[idx] + baseSplit.lines[idx].length + sep.length);
  }
  const edits = [
    ...leftHunks.map((h) => ({
      start: lineOffsets[h.baseStart] ?? base.length,
      end: lineOffsets[h.baseEnd] ?? base.length,
      text: h.added.length ? h.added.join(eol) + eol : "",
    })),
    ...rightHunks
      .filter((rightHunk) => !leftHunks.some((leftHunk) => sameHunk(leftHunk, rightHunk)))
      .map((h) => ({
        start: lineOffsets[h.baseStart] ?? base.length,
        end: lineOffsets[h.baseEnd] ?? base.length,
        text: h.added.length ? h.added.join(eol) + eol : "",
      })),
  ].sort((a, b) => b.start - a.start);

  let merged = base;
  for (const edit of edits) {
    merged = merged.slice(0, edit.start) + edit.text + merged.slice(edit.end);
  }
  const verification = semanticVerify(filePath, merged, ts);
  if (!verification.ok) return { merged: false, mergedContent: null, conflictReason: verification.reason };
  return { merged: true, mergedContent: merged, conflictReason: null };
}

// ---------------------------------------------------------------------------
// Solution-style tsconfig leaf expansion
// ---------------------------------------------------------------------------

function canonicalPath(file) {
  try {
    return fs.existsSync(file) ? fs.realpathSync(file) : path.resolve(file);
  } catch {
    return path.resolve(file);
  }
}

// Expands a root tsconfig recursively through `references` to leaf shards.
// A config with an empty `files` list and references is a solution root and
// is not itself a leaf. A config with references plus its own files or
// include is both a leaf and a parent. Missing references and reference
// cycles are reported as errors with ids `missing-reference` and
// `reference-cycle` instead of throwing.
export function expandLeafTsconfigs(rootConfigPath) {
  const leaves = [];
  const errors = [];
  const seenLeaves = new Set();
  const stack = [];

  function visit(configFile) {
    const canonical = canonicalPath(configFile);
    if (stack.includes(canonical)) {
      errors.push({
        id: "reference-cycle",
        message: `tsconfig reference cycle at ${path.basename(configFile)}`,
        path: toForwardSlash(configFile),
      });
      return;
    }
    if (!fs.existsSync(configFile)) {
      errors.push({
        id: "missing-reference",
        message: `referenced tsconfig not found: ${toForwardSlash(configFile)}`,
        path: toForwardSlash(configFile),
      });
      return;
    }
    let config;
    try {
      config = parseJsonc(fs.readFileSync(configFile, "utf8"));
    } catch (error) {
      errors.push({
        id: "invalid-tsconfig",
        message: `could not parse tsconfig ${toForwardSlash(configFile)}: ${String(error?.message ?? error)}`,
        path: toForwardSlash(configFile),
      });
      return;
    }
    const references = Array.isArray(config.references) ? config.references : [];
    const hasOwnSources =
      (Array.isArray(config.files) && config.files.length > 0) ||
      (Array.isArray(config.include) && config.include.length > 0);
    const isEmptySolutionRoot =
      references.length > 0 &&
      Array.isArray(config.files) && config.files.length === 0 &&
      !Array.isArray(config.include);
    const isLeaf = !isEmptySolutionRoot && (references.length === 0 || hasOwnSources);
    if (isLeaf && !seenLeaves.has(canonical)) {
      seenLeaves.add(canonical);
      leaves.push(path.resolve(configFile));
    }
    if (references.length === 0) return;
    stack.push(canonical);
    for (const ref of references) {
      const refValue = typeof ref === "string" ? ref : ref?.path;
      if (typeof refValue !== "string" || refValue.length === 0) continue;
      const refPath = path.resolve(path.dirname(configFile), refValue);
      const refFile = fs.existsSync(refPath) && fs.statSync(refPath).isDirectory()
        ? path.join(refPath, "tsconfig.json")
        : refPath;
      visit(refFile);
    }
    stack.pop();
  }

  if (rootConfigPath) visit(path.resolve(String(rootConfigPath)));
  return { leaves, errors };
}

// Raw compilerOptions of one tsconfig with `extends` already folded by hand
// for the no-TypeScript fallback. The worker prefers ts.parseJsonConfigFileContent
// when the consumer typescript package is present.
export function readRawCompilerOptions(configPath) {
  const warnings = [];
  const seen = new Set();
  function read(file) {
    const canonical = canonicalPath(file);
    if (seen.has(canonical) || !fs.existsSync(file)) return {};
    seen.add(canonical);
    let config;
    try {
      config = parseJsonc(fs.readFileSync(file, "utf8"));
    } catch {
      return {};
    }
    if (Array.isArray(config.compilerOptions?.plugins) && config.compilerOptions.plugins.length > 0) {
      warnings.push(`stripped untrusted tsconfig plugins from ${toForwardSlash(file)}`);
    }
    let base = {};
    const ext = config.extends;
    const extList = Array.isArray(ext) ? ext : ext ? [ext] : [];
    for (const entry of extList) {
      if (typeof entry !== "string") continue;
      let candidate = path.resolve(path.dirname(file), entry);
      if (!candidate.endsWith(".json")) candidate += ".json";
      if (fs.existsSync(candidate) && fs.statSync(candidate).isDirectory()) candidate = path.join(candidate, "tsconfig.json");
      base = { ...base, ...read(candidate) };
    }
    const own = { ...(config.compilerOptions ?? {}) };
    delete own.plugins;
    return { ...base, ...own };
  }
  const options = read(path.resolve(String(configPath)));
  return { options, warnings };
}
