import fs from 'node:fs';
import path from 'node:path';

function findResultsDir(): string {
  const candidates = [
    path.resolve(process.cwd(), '../evals/results'),
    path.resolve(process.cwd(), 'evals/results'),
  ];
  for (const dir of candidates) {
    if (fs.existsSync(dir)) return dir;
  }
  return candidates[0];
}

const RESULTS_DIR = findResultsDir();

export interface CaseStats {
  n: number;
  fastest: number;
  median: number;
  mean: number;
  standardDeviation: number;
  p95: number;
  slowest: number;
  total: number;
}

export interface LatencyStats {
  p50: number;
  p95: number;
  p99?: number;
  max: number;
  n: number;
}

export interface CorrectnessJson {
  repo: string;
  commit: string;
  fuseBuild: string;
  cases: number;
  breaking: number;
  neutral: number;
  falseGreen: number;
  falseRedCases: number;
  falseRedErrors: number;
  unverifiableErrors: number;
  deferredByCompilerErrors: number;
  messageMismatchErrors: number;
  partialMisses: number;
  exactAgreement: number;
  fileAgreement: number;
  fuseUnanswered: number;
  fuseStats: CaseStats;
  dotnetStats: CaseStats;
}

export interface SelectionJson {
  repo: string;
  commit: string;
  fuseBuild: string;
  requested: number;
  withFailures: number;
  missedCases: number;
  unverifiedCases: number;
  missedTests: number;
  totalTests: number;
  meanSelectedFraction: number;
  meanRunFraction: number;
  shadowRuns: number;
  msbuildRuns: number;
  fuseStats: CaseStats;
  dotnetStats: CaseStats;
}

export interface BaselineLspMeasure {
  name: string;
  version: string;
  coldReadyMs: number;
  hover: LatencyStats;
  implementation: LatencyStats;
  implementationCount: number;
  workspaceSymbol: LatencyStats;
  workspaceSymbolCount: number;
  workingSetMb: number;
  peakWorkingSetMb: number;
  supportsCodeLens: boolean;
  supportsHeadDeltaDiagnostics: boolean;
  note: string | null;
}

export interface IdeJson {
  repo: string;
  commit: string;
  fuseBuild: string;
  dotnetSdk: string;
  projects: number;
  targetFile: string;
  targetSymbol: string;
  consumerFile: string;
  coldReadyMs: number;
  warmCacheReadyMs: number;
  hover: LatencyStats;
  codeLens: LatencyStats;
  codeLensCount: number;
  implementation: LatencyStats;
  implementationCount: number;
  declaration: LatencyStats;
  declarationCount: number;
  definition: LatencyStats;
  workspaceSymbol: LatencyStats;
  workspaceSymbolCount: number;
  semanticTokensFull: LatencyStats;
  semanticTokensDelta: LatencyStats;
  incrementalDiagnostic: LatencyStats;
  introducedDiagnosticVerified: boolean;
  sharedEnginePid: number;
  cliCheckSharedSamePid: boolean;
  cliCheckWhileLspOpenMs: number;
  engineWorkingSetMb: number;
  enginePeakWorkingSetMb: number;
  engineIdleWorkingSetMb: number;
  baselineLsp: BaselineLspMeasure | null;
  gateFailures: string[];
}

export interface LatencyJson {
  repo: string;
  commit: string;
  fuseBuild: string;
  coldCleanMs: number;
  coldBodyEditMs: number;
  bodyEdit: LatencyStats;
  signatureEdit: LatencyStats;
  warmUnchanged: LatencyStats;
  part: string;
  testRound: LatencyStats | null;
  engineWorkingSetMb: number;
  enginePeakWorkingSetMb: number;
  engineIdleWorkingSetMb: number;
  multiAgent?: {
    writers?: { longestGateWaitMs: number; unanswered: number };
    builds?: { collisions: number; wallMs: number };
    stops?: { changedFiles: number; firstMs: number; repeat: LatencyStats; mostReused: number };
    tests?: { aloneMs: number; pairWallMs: number; notPassed: number };
  } | null;
}

export interface AttributionJson {
  repo: string;
  ownWithoutSessions: number;
  otherWithoutSessions: number;
  ownWithSessions: number;
  otherWithSessions: number;
  leftToOtherSessions: number;
  msWithoutSessions: LatencyStats;
  msWithSessions: LatencyStats;
}

export interface ConcurrencyLevel {
  callers: number;
  wallMs: number;
  queue: LatencyStats;
  engine: LatencyStats;
  errors: number;
  timeouts: number;
  busyAnswers: number;
  unanswered: number;
  statusTimeouts: number;
  enginePeakWorkingSetMb: number;
}

export interface ConcurrencyJson {
  repo: string;
  coldStartMs?: number;
  levels: ConcurrencyLevel[];
  enginePeakWorkingSetMb: number;
  engineIdleWorkingSetMb: number;
  gateFailures: string[];
}

export interface SwarmJson {
  repo: string;
  worktrees: {
    secondaryWorktrees: number;
    singleWorktreeWorkingSetMb: number;
    sharedEnginePidCount: number;
    multiWorktreeWorkingSetMb: number;
    multiWorktreeIdleWorkingSetMb: number;
    zeroRestoreColdCheck: LatencyStats;
    zeroRestoreEditCheck: LatencyStats;
  };
  marginalWorkingSetMbPerWorktree: number;
  checkBrief: { latency: LatencyStats };
  judge: { combine: LatencyStats; combinePassed: boolean; race: LatencyStats; racePassed: boolean };
  batch: { requests: number; responses: number; totalMs: number; exitCode: number };
  graph: { graphJson: LatencyStats; impactJson: LatencyStats };
  planBrief?: { planCompileMs: number; planSlices: number; planWaves: number; briefLatency: LatencyStats } | null;
  gatePassed: boolean;
  gateFailures: string[];
}

export interface RefactorJson {
  repo: string;
  outline: {
    directory: string;
    fileCount: number;
    rawSourceBytes: number;
    skeleton: { wallLatency: LatencyStats; compressionRatio: number };
    types: { wallLatency: LatencyStats; compressionRatio: number };
  };
  find?: {
    query: string;
    cSharpWallLatency: LatencyStats;
    allAssetsWallLatency: LatencyStats;
  } | null;
  refs: { symbol: string; wallLatency: LatencyStats; implementations: number; references: number };
  path?: { wallLatency: LatencyStats; pathCount: number; shortestHops: number } | null;
  rename: { preview: { previewLatency: LatencyStats; previewClean: boolean }; buildExitCode: number | null };
  move: { preview: { previewLatency: LatencyStats; previewClean: boolean }; buildExitCode: number | null };
}

export interface AnalyzersJson {
  files: number;
  compilationWide: boolean;
  coldCheckMs: number;
  postEditHook: LatencyStats;
  checkOneFile: LatencyStats;
  checkManyFiles: LatencyStats;
  manyFiles: number;
  reportedByCheck: boolean;
  leftOutByHook: boolean;
  enginePeakWorkingSetMb: number;
  engineIdleWorkingSetMb: number;
}

export interface ScaleJson {
  filesTotal: number;
  filesChanged: number;
  projectsTotal: number;
  checkMs: number;
  filesChecked: number;
  enginePeakWorkingSetMb: number;
  engineIdleWorkingSetMb: number;
  scaleFactor: number;
}

export interface BisectJson {
  candidates: number;
  badIndex: number;
  wall: LatencyStats;
  gatePassed: boolean;
}

export interface FrontendJson {
  nodeVersion: string;
  cases: Array<{ name: string; verdict: string; fuseMilliseconds: number }>;
  gatePassed: boolean;
}

export interface CrossStackJson {
  inventory: Record<string, number>;
  probes: Array<{ name: string; found: boolean; milliseconds: number }>;
  gatePassed: boolean;
}

export interface StaleJson {
  postEditErrors: number;
  checkErrors: number;
  stopBlocked: boolean;
  staleDelivered: number;
}

export interface RepoMeta {
  name: 'NodaTime' | 'Polly' | 'Jellyfin' | 'OrchardCore';
  role: string;
  url: string;
  projects: number;
  solution: string;
  note?: string;
}

export const BENCHMARK_REPOS: RepoMeta[] = [
  {
    name: 'NodaTime',
    role: 'Date & Time Library',
    url: 'https://github.com/nodatime/nodatime',
    projects: 15,
    solution: 'src/NodaTime.slnx',
  },
  {
    name: 'Polly',
    role: 'Resilience Library (xUnit v3 / MTP)',
    url: 'https://github.com/App-vNext/Polly',
    projects: 15,
    solution: 'Polly.slnx',
  },
  {
    name: 'Jellyfin',
    role: 'Media Server (OpenAPI + xUnit v3)',
    url: 'https://github.com/jellyfin/jellyfin',
    projects: 41,
    solution: 'Jellyfin.slnx',
  },
  {
    name: 'OrchardCore',
    role: 'Modular CMS & TypeScript Monorepo',
    url: 'https://github.com/OrchardCMS/OrchardCore',
    projects: 263,
    solution: 'OrchardCore.slnx',
    note: 'Selection skipped because OrchardCore.slnx includes functional/integration test suites requiring external runners.',
  },
];

function stampOf(filename: string): string {
  const m = filename.match(/(\d{8}-\d{4,6})\.json$/);
  return m ? m[1] : filename;
}

function readLatest<T>(prefix: string): { file: string; data: T } | null {
  if (!fs.existsSync(RESULTS_DIR)) return null;
  const matches = fs
    .readdirSync(RESULTS_DIR)
    .filter((f) => f.startsWith(prefix) && f.endsWith('.json'))
    .sort((a, b) => stampOf(a).localeCompare(stampOf(b)));
  const latest = matches.at(-1);
  if (!latest) return null;
  return {
    file: latest,
    data: JSON.parse(fs.readFileSync(path.join(RESULTS_DIR, latest), 'utf8')) as T,
  };
}

function requireLatest<T>(prefix: string): { file: string; data: T } {
  const result = readLatest<T>(prefix);
  if (!result) throw new Error(`Missing required eval result file matching ${prefix}*.json in ${RESULTS_DIR}`);
  return result;
}

// Half-up rounding per AGENTS.md:
// seconds: 2 decimals below 10 s, 1 decimal from 10 s
// ms & MB: whole numbers with thousands separators
// percentages: at most 1 decimal
export function roundHalfUp(value: number, decimals = 0): number {
  const factor = 10 ** decimals;
  return Math.floor(value * factor + 0.5 + 1e-12) / factor;
}

export function fmtSeconds(seconds: number): string {
  const r2 = roundHalfUp(seconds, 2);
  if (r2 < 10) return `${r2.toFixed(2)} s`;
  return `${roundHalfUp(seconds, 1).toFixed(1)} s`;
}

export function fmtMs(ms: number): string {
  return `${roundHalfUp(ms, 0).toLocaleString('en-US')} ms`;
}

export function fmtMsPrecise(ms: number): string {
  if (ms < 10) return `${roundHalfUp(ms, 1).toFixed(1)} ms`;
  return `${roundHalfUp(ms, 0).toLocaleString('en-US')} ms`;
}

export function fmtMb(mb: number): string {
  return `${roundHalfUp(mb, 0).toLocaleString('en-US')} MB`;
}

export function fmtInt(n: number): string {
  return Math.round(n).toLocaleString('en-US');
}

export function fmtTimes(ratio: number): string {
  return `${roundHalfUp(ratio, 1).toFixed(1)}x`;
}

export function fmtPct(fraction: number): string {
  return `${roundHalfUp(fraction * 100, 1).toFixed(1)}%`;
}

export interface RepoBenchmarks {
  meta: RepoMeta;
  correctness: { file: string; data: CorrectnessJson };
  selection: { file: string; data: SelectionJson } | null;
  ide: { file: string; data: IdeJson };
  latency: { file: string; data: LatencyJson };
  attribution: { file: string; data: AttributionJson };
  concurrency: { file: string; data: ConcurrencyJson };
  swarm: { file: string; data: SwarmJson };
  refactor: { file: string; data: RefactorJson };
}

export const REPO_BENCHMARKS: RepoBenchmarks[] = BENCHMARK_REPOS.map((meta) => ({
  meta,
  correctness: requireLatest<CorrectnessJson>(`correctness-${meta.name}-`),
  selection: readLatest<SelectionJson>(`selection-${meta.name}-`),
  ide: requireLatest<IdeJson>(`ide-${meta.name}-`),
  latency: requireLatest<LatencyJson>(`latency-${meta.name}-`),
  attribution: requireLatest<AttributionJson>(`attribution-${meta.name}-`),
  concurrency: requireLatest<ConcurrencyJson>(`concurrency-${meta.name}-`),
  swarm: requireLatest<SwarmJson>(`swarm-${meta.name}-`),
  refactor: requireLatest<RefactorJson>(`refactor-${meta.name}-`),
}));

export const FIXTURE_BENCHMARKS = {
  analyzers: requireLatest<AnalyzersJson>('analyzers-analyzer-fixture-'),
  scale: requireLatest<ScaleJson>('scale-scale-fixture-'),
  bisect: requireLatest<BisectJson>('bisect-fixture-'),
  frontend: requireLatest<FrontendJson>('frontend-frontend-fixture-'),
  crossStack: requireLatest<CrossStackJson>('cross-stack-cross-stack-fixture-'),
  stale: requireLatest<StaleJson>('stale-fixture-'),
};

export const PROVENANCE = {
  version: '9.0.0',
  date: '2026-12-28',
  dotnetSdk: '11.0.101',
  nodeVersion: FIXTURE_BENCHMARKS.frontend.data.nodeVersion,
  host: 'AMD Ryzen Threadripper PRO 5955WX (16 cores / 32 threads, 125 GiB RAM, Ubuntu Linux x64)',
  client: 'NativeAOT linux-x64 fuse + ReadyToRun fuse-engine.dll',
  baselineLsp: 'csharp-ls 0.30.0 (Rusne)',
};

// Precomputed summary metrics used across hero, README parity, and docs.
export const SUMMARY = (() => {
  const standardRepos = REPO_BENCHMARKS.filter((r) => r.meta.name !== 'OrchardCore');
  const checkSpeedups = standardRepos.map((r) => r.correctness.data.dotnetStats.median / r.correctness.data.fuseStats.median);
  const testRepos = REPO_BENCHMARKS.filter((r) => r.selection !== null);
  const testSpeedups = testRepos.map((r) => r.selection!.data.dotnetStats.median / r.selection!.data.fuseStats.median);
  const orchardIde = REPO_BENCHMARKS.find((r) => r.meta.name === 'OrchardCore')!.ide.data;
  const jellyfin = REPO_BENCHMARKS.find((r) => r.meta.name === 'Jellyfin')!;
  const polly = REPO_BENCHMARKS.find((r) => r.meta.name === 'Polly')!;
  const totalCorrectnessCases = REPO_BENCHMARKS.reduce((acc, r) => acc + r.correctness.data.cases, 0);
  const totalFalseGreen = REPO_BENCHMARKS.reduce((acc, r) => acc + r.correctness.data.falseGreen, 0);
  const totalFalseRed = REPO_BENCHMARKS.reduce((acc, r) => acc + r.correctness.data.falseRedCases, 0);
  const totalSelectionCases = testRepos.reduce((acc, r) => acc + r.selection!.data.requested, 0);
  const totalMissedSelection = testRepos.reduce((acc, r) => acc + r.selection!.data.missedCases, 0);

  return {
    checkSpeedupMin: Math.min(...checkSpeedups),
    checkSpeedupMax: Math.max(...checkSpeedups),
    testSpeedupMin: Math.min(...testSpeedups),
    testSpeedupMax: Math.max(...testSpeedups),
    orchardWarmRestartSec: orchardIde.warmCacheReadyMs / 1000,
    orchardBaselineSec: (orchardIde.baselineLsp?.coldReadyMs ?? 0) / 1000,
    orchardRestartSpeedup: (orchardIde.baselineLsp?.coldReadyMs ?? 0) / orchardIde.warmCacheReadyMs,
    orchardImplCount: orchardIde.implementationCount,
    orchardImplMs: orchardIde.implementation.p50,
    orchardHoverMs: orchardIde.hover.p50,
    orchardCodeLensMs: orchardIde.codeLens.p50,
    orchardIdleMb: orchardIde.engineIdleWorkingSetMb,
    orchardBaselineMb: orchardIde.baselineLsp?.workingSetMb ?? 0,
    jellyfinCheckFuseSec: jellyfin.correctness.data.fuseStats.median,
    jellyfinCheckDotnetSec: jellyfin.correctness.data.dotnetStats.median,
    pollyCheckFuseSec: polly.correctness.data.fuseStats.median,
    pollyCheckDotnetSec: polly.correctness.data.dotnetStats.median,
    totalCorrectnessCases,
    totalFalseGreen,
    totalFalseRed,
    totalSelectionCases,
    totalMissedSelection,
  };
})();
