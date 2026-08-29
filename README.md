# Local Coding Intelligence

A **fully local, privacy-preserving Windows desktop app** that lets you point at any code
repository on your machine and reason over it — ask questions, refactor, re-implement,
and add features — using **on-device AI models only**. Every token of inference runs on
your CPU or NPU via **Foundry Local**; no code and no prompts ever leave the device.

> Think of it as a lightweight, local-first "chat with your repo" IDE: a read-only,
> Visual-Studio-style code viewer on the left, and an agentic chat + file explorer on the right.

---

## Table of contents

1. [Intent](#intent)
2. [Key features](#key-features)
3. [UI layout](#ui-layout)
4. [How it works (end-to-end workflow)](#how-it-works)
5. [Architecture](#architecture)
6. [The agentic tool loop](#the-agentic-tool-loop)
7. [Code graph (tree-sitter) & trigram index](#code-graph-tree-sitter--trigram-index)
8. [On-device models (Foundry Local)](#on-device-models-foundry-local)
9. [Chat memory & compaction](#chat-memory--compaction)
10. [Tech stack](#tech-stack)
11. [Project structure](#project-structure)
12. [Build & run](#build--run)
13. [Configuration](#configuration)
14. [Where data is stored](#where-data-is-stored)
15. [Privacy](#privacy)

---

## Intent

Developers increasingly want AI help *on their own code* but are blocked by privacy,
compliance, cost, and connectivity concerns with cloud LLMs. **Local Coding Intelligence**
solves this by keeping the entire loop — model, context retrieval, and edits — **on the
device**:

- **Private by construction.** Source, prompts, and responses stay local. The only network
  egress is Foundry Local's one-time model/execution-provider download.
- **CPU/NPU only.** It deliberately targets execution providers that run on **NPU or CPU**
  (never a GPU-exclusive path), so it works on ordinary laptops and Copilot+ PCs.
- **Repo-aware, hybrid retrieval** — a **tree-sitter code graph**, a **trigram (lexical) index**,
  and a **semantic (embedding) index** are fused so the agent finds code by *symbol* (definitions,
  references, members), by exact identifiers, and by concept/meaning. Indexes are built once per
  project and updated incrementally (never fully rebuilt on startup).
- **Transparent.** The chat shows the actual step-by-step workflow (prompt → retrieval →
  model → tools → answer) so you can see *how* an answer was produced.

---

## Key features

- **Maximized, VS-like shell** — a 3:1 split: left ¾ is a **read-only, tabbed, syntax-highlighted
  code viewer**; right ¼ switches between **Explorer** (repo tree) and **Chat** via bottom tabs.
- **Open any local repo** — `File ▸ Open Repository`. Double-click a file in the tree to open it
  in a tab. The last repo is reloaded automatically on restart.
- **Rendered README landing** — whenever a repo is loaded, its `README.md` opens by default and is
  shown **rendered** (headings, lists, tables, **clickable links**, and **images** including SVG
  badges — not raw Markdown). If there is no `.md` README the app falls back to a `README.txt`
  (shown as plain text). Any `.md`/`.markdown` file opens rendered.
- **Selectable, copyable text everywhere** — the code viewer, the rendered Markdown view, and the
  chat (messages *and* workflow-step lines) all allow text selection and copy (Ctrl+C / right-click).
- **Agentic chat over the repo** — ask questions, request refactors, re-implement methods, or add
  features. The agent can **search, read, and edit** files on disk.
- **Live workflow trace** — every turn shows labeled steps (`PROMPT`, `RETRIEVE`, `MODEL`,
  `TOOL`, `RESULT`, `FINAL`) with the real data used, *before* the final answer. The `RETRIEVE`
  step spells out the **exact query terms/expressions** fired at the code graph and trigram index —
  including **how the terms are combined** (OR/union across terms; each term an AND-of-trigrams
  substring match) — and every step is also appended to a single combined **`logs/prompt-trace.log`**.
- **Edits are applied to disk** — when the agent changes a file, the write is atomic, the
  **trigram index updates**, and any open tab **auto-refreshes** (read-only viewer; the AI is the
  only writer).
- **Changes are compiled & verified** — after editing code the agent runs a build, reports the
  result, and tries to fix compile errors. The app never claims a change it didn't actually make.
- **Per-repo chat memory** — conversation history is retained per repository and **compacted**
  automatically as it grows.
- **On-device model management** — pick from CPU/NPU-capable models in the `Model` menu; the app
  selects a working device variant with automatic fallback.

---

## UI layout

```
+------------------------------------------------------------------------------------+
| File   Model                                                                       |  <- menu
+---------------------------------------------------+--------------------------------+
| [ File1.cs ][ File2.cs x ]      (top tabs)        |            Explorer / Chat     |
|                                                   |                                |
|                                                   |   (repo tree)  |  (agent chat) |
|      read-only, syntax-highlighted code           |                                |
|                (left 3/4)                         |          (right 1/4)           |
|                                                   |                                |
|                                                   |  [ Explorer ][ Chat ]  <- tabs |
+---------------------------------------------------+--------------------------------+
| status: repo / indexing / model                        NPU|CPU     model name      |  <- status bar
+------------------------------------------------------------------------------------+
```

On load the repo's **README is opened and rendered** in the left pane by default. Markdown files
(`.md`/`.markdown`) are shown as a rendered document; all other files use the read-only,
syntax-highlighted code viewer.

---

## How it works

A single chat turn runs an **agentic ReAct loop** entirely on-device. The chat surfaces each
real stage as a workflow step:

```
You        ->  "What does the ChatOrchestrator class do?"
PROMPT     ->  Received your prompt. Preparing local context.
RETRIEVE   ->  Trigram index -> pulled 3 excerpt(s): ChatOrchestrator.cs:9, ChatViewModel.cs:79, ...
MODEL      ->  Sent prompt + retrieved context to qwen2.5-coder-1.5b (CPU). Reasoning...
MODEL      ->  Model chose the 'read_file' tool.        (only if the agent needs more context)
TOOL       ->  Reading Services/ChatOrchestrator.cs...
RESULT     ->  Read 260 line(s) from file.
MODEL      ->  Sent the tool result back to the model to continue.
FINAL      ->  Composed the final answer.
Assistant  ->  "The ChatOrchestrator class coordinates ..."   (the answer)
```

Step by step:

1. **Prompt.** Your message is received; a workflow step is emitted.
2. **Retrieve.** `CodeRetrievalService` grounds the model with the **tree-sitter code graph**
   (symbol definitions/references), the lexical **trigram index**, and the **semantic embedding
   index** — fusing trigram + semantic with Reciprocal Rank Fusion, plus the active document and
   any `@file` mentions — assembles a budgeted context block, and reports which excerpts (and the
   exact query terms) it pulled in.
3. **Reason.** The prompt + retrieved context + compacted history are sent to the local model
   through `FoundryLocalService`.
4. **Act (optional).** The model replies with a single JSON action. If it's a **tool** call
   (search/read/edit/…), the app executes it, streams back a short result, and loops. Edits are
   written to disk atomically.
5. **Answer.** When the model emits a `final` action (or plain prose), the answer is rendered as
   the assistant bubble after the step trace.

---

## Architecture

Single WPF project, **MVVM**, with a dependency-injected service layer. Views bind to view
models; view models orchestrate services; services own all logic and I/O. All model calls,
indexing, and file I/O run off the UI thread and marshal back through the dispatcher.

```
        Views (WPF/XAML)              ViewModels (CommunityToolkit.Mvvm)         Services
  ┌───────────────────────┐     ┌──────────────────────────────┐     ┌──────────────────────────┐
  │ MainWindow            │────▶│ MainViewModel                │────▶│ IRepositoryService       │
  │  ├ CodeDocumentView   │     │  ├ ExplorerViewModel         │     │ ITrigramIndexService     │
  │  ├ ExplorerView       │     │  ├ ChatViewModel             │     │ ICodeRetrievalService    │
  │  └ ChatView           │     │  └ DocumentViewModel         │     │ IChatOrchestrator        │
  └───────────────────────┘     └──────────────────────────────┘     │ IFoundryLocalService     │
                                                                      │ IWorkspaceEditService    │
                                                                      │ IChatStore               │
                                                                      │ IFileWatcherService      │
                                                                      │ ISettingsService         │
                                                                      └──────────────────────────┘
```

**Service responsibilities**

| Service | Responsibility |
|---|---|
| `FoundryLocalService` | Initializes Foundry Local, lists CPU/NPU model variants, loads the chat model (device-preference + fallback) and the embedding model, streams chat completions, produces embeddings. |
| `RepositoryService` | Opens a repo, computes a stable `RepoId`, enumerates files, applies ignore globs, path-safety checks. |
| `TrigramIndexService` | Builds/persists/incrementally-updates the lexical trigram inverted index; answers substring searches. |
| `SemanticIndexService` | Chunks + embeds files into vectors; persists/incrementally-updates them; answers cosine-similarity (concept) searches. |
| `CodeGraphService` | Parses sources with **tree-sitter** into a navigable symbol graph (definitions + call edges); answers find-definition / find-references / list-symbols. |
| `CodeRetrievalService` | Seeds code-graph symbols, then fuses trigram + semantic results (RRF) into a budgeted RAG context block and reports the excerpts (and query terms) pulled. |
| `ChatOrchestrator` | The agentic ReAct loop: prompt → hybrid retrieval → model → tools (incl. `search_code`, `find_definition`, `build`) → answer; emits workflow steps. |
| `WorkspaceEditService` | Applies agent edits to disk atomically (write/create/apply-edit/delete) with repo path guards; raises change events. |
| `BuildService` | Compiles the repo (`dotnet build` or a custom command) so edits are verified. |
| `ChatStore` | Loads/saves per-repo chat sessions (history + rolling summary). |
| `FileWatcherService` | Watches the repo; debounced events drive tab refresh + both indexes' updates. |
| `SettingsService` | Loads `appsettings.json` defaults and user `settings.json`; owns app-data paths. |

**Process model**: everything is in-process. The AI viewer is read-only; the **agent** is the
only writer, and its writes flow back to the UI via `FileWatcherService`/`WorkspaceEditService`.

---

## The agentic tool loop

The agent is **model-agnostic**: rather than relying on provider-specific function-calling
(which small local models handle unreliably), it uses a strict **JSON action protocol**. The
system prompt instructs the model to reply with exactly one fenced ```json object per turn:

| Action | Purpose |
|---|---|
| `search_code` | Hybrid search: **tree-sitter symbol graph** (definitions, ranked, with kind + file:line) then trigram substring hits. |
| `find_definition` | Jump to where a symbol (function/method/class/…) is **defined**. |
| `find_references` | List where a symbol is **called/used** (callers), most cross-cutting first. |
| `list_symbols` | Outline all symbols defined in a file. |
| `list_dir` | List a directory. |
| `read_file` | Read a file (optional line range). |
| `write_file` | Overwrite/create a file with full content. |
| `create_file` | Create a new file. |
| `apply_edit` | Replace a unique `oldString` with `newString`. |
| `delete_file` | Delete a file. |
| `build` | Compile the repository and return errors — used to verify edits. |
| `final` | End the loop with the answer to the user. |

Safety: all paths are validated to stay **inside the repo root**, ignored/binary locations are
refused, and the loop is bounded by `MaxAgentIterations`. Every edit is written atomically
(temp file + move) and immediately re-indexed.

**Loop guard:** weak local models can get stuck repeating the same tool call (e.g. re-reading the
same file). The orchestrator fingerprints each tool call; an exact repeat is not re-executed (the
prior result is returned with a nudge to finish), and after a few repeats — or on hitting the step
limit — it forces a final, tool-free answer from the context already gathered instead of looping.
`read_file` also returns whole small/medium files (and a generous, labeled window for large ones)
so a single read is usually enough to answer.

---

## Retrieval architecture: code graph + trigram + semantic

Search is built from three complementary local layers, fused for higher relevance than any alone:

### Symbol layer — the tree-sitter code graph (`CodeGraphService`)
Every supported source file (C, C++, C#, and other tree-sitter grammars) is parsed into an AST and
distilled into a **navigable code graph**:
- **Definitions** — functions, methods, classes, structs, enums, unions, namespaces, fields,
  properties — each with its *kind*, *qualified name*, *container*, *source span*, and *signature*.
- **Call edges** — which function calls which (`call_expression` / `invocation_expression`),
  enabling **find-references** and "who calls this" reasoning.
- Persisted per repo (`codegraph.json`), built in the background on load and updated incrementally
  as files change. Runs on the bundled native tree-sitter grammars (win-arm64 / win-x64) — no
  network, no model.

This makes the index **navigable and symbol-aware**: the agent can ask *find the definition of X*,
*who calls X*, or *outline this file*, and "which method does X" is answered structurally
(ranked definitions) rather than by substring luck. Example — for *"which method decides whether an
activity is user- or system-initiated?"* the graph surfaces the `Classify` method and, via call
edges, shows it is the one invoked across multiple monitors (the central decision) rather than the
per-monitor helper functions.

### Lexical layer — the trigram inverted index (`TrigramIndexService`)
A persistent **trigram inverted index** (the classic Russ Cox / Google Code Search approach) for
exact/substring matching, and for any file the code graph doesn't parse:
- Each indexed file contributes the set of its 3-character substrings (case-folded); the index
  maps **trigram → file ids**.
- A query is decomposed into trigrams; candidate files are the **intersection** of their posting
  lists, then ranked by exact/positional match.
- **Binary files** and files above `MaxFileBytes` are skipped, along with ignore globs
  (`.git`, `node_modules`, `bin`, `obj`, …).
- Persisted per repo (`index.json`) and **incrementally updated** whenever files change.

Trigram is exact/lexical: great for known identifiers, but it can't match by meaning
("authenticate a user" won't find `CheckSecret`/`GrantSession`).

### Semantic — embedding index
A persistent **semantic index** backed by a local, code-capable embedding model
(**`qwen3-embedding-0.6b`** via Foundry Local, CPU, 1024-dim):
- Each file is split into overlapping **line-window chunks**; each chunk is embedded once into an
  L2-normalized vector (`SemanticIndexService`).
- A query is embedded (with a short retrieval instruction that Qwen3-Embedding uses) and compared
  by **cosine similarity** (= dot product for unit vectors) to return the most *conceptually*
  similar chunks — even when they share no words with the query.
- Persisted per repo (`semantic.bin`) and updated incrementally (see below).
- Runs entirely on-device; the embedding model loads **concurrently** with the chat model.

### Incremental indexing (build once, then only the delta)
Embedding is the expensive step, so the semantic index is built **once per project** and then kept
up to date incrementally — it is **never** fully rebuilt on startup:
- The index stores a per-file fingerprint (**last-write time + size + content hash**). A persistent
  **project registry** (`projects.json`) records each opened project's path, semantic status,
  embedding model, chunk/file counts, and first-indexed / last-opened / last-closed timestamps.
- On open, `ReconcileAsync` compares the current repo against the stored fingerprints and embeds
  **only new or timestamp-changed files**, drops deleted files, and leaves unchanged files
  untouched (a stat-only scan — no re-reading unchanged files). A brand-new project reconciles
  into a full first build.
- **Session edits** (files changed by prompts) update the index immediately.
- The build is **resumable**: progress is checkpointed to disk periodically, so an interrupted
  first build continues from where it left off on the next open instead of starting over.
- The embedding model is CPU-only in the Foundry catalog (no NPU variant is offered), so first-build
  speed is bounded by **excluding build artifacts** (build-output dirs and binary/artifact
  extensions — see `IgnoreGlobs` / `SkipIndexExtensions`), a **per-file chunk cap**
  (`SemanticMaxChunksPerFile`, large files use bigger windows), batching, and the overall
  `SemanticMaxChunks` cap — rather than by swapping the model. The build runs in the background with
  a live progress indicator, and subsequent opens only reconcile the delta.

### Fusion (Reciprocal Rank Fusion)
Both the `search_code` tool and the up-front RAG context builder (`CodeRetrievalService`) run the
lexical and semantic retrievers and merge their rankings with **Reciprocal Rank Fusion**
(`score = Σ 1 / (RrfK + rank)`), keyed by file/line. `search_code` tags each result `[lex]`,
`[sem]`, or `[both]`. If no embedding model is available, retrieval **degrades gracefully to
trigram-only** with no error. `CodeRetrievalService` still prioritizes the **active document** and
explicit `@path` mentions first, within a configurable byte budget.
### Retrieval transparency & the combined prompt-trace log
Every prompt streams its **execution steps** into the chat (PROMPT → RETRIEVE → MODEL → TOOL →
RESULT → FINAL). The **RETRIEVE** step is fully explicit about *what was searched for* and *how the
terms were combined* — alongside the excerpts it pulled, it lists the exact query expressions fired
at each layer, annotated with their boolean semantics:

```
RETRIEVE  Code graph + trigram -> pulled 12 relevant excerpt(s): README.md, SystemProcessClassifier.h:47, …
            active document: README.md
            code-graph symbol tokens [OR/union across tokens; each symbol ranked by how many tokens overlap its name]: user, initiated, activity, system
            code-graph matched symbols: IsUserProcess, SystemProcessClassifier, IsSystemExePath, …
            trigram index terms [OR/union across terms; each term = substring match (all of its trigrams ANDed)]: user, initiated, activity, system
```

The combination is a mix of AND and OR: **within** a single term the trigram index requires *all*
of that term's 3-grams (an AND that yields a substring match), while **across** the extracted
concept tokens the results are OR-ed (unioned) so every concept is represented. The `search_code`
tool likewise echoes the `terms fired [OR/union across terms; each term = substring / trigram-AND;
the full phrase is tried first as a single term]: [...]` it expanded a query into. Every one of
these steps — for **every** prompt across all repos and sessions — is also appended verbatim to a
single combined trace file, **`logs/prompt-trace.log`**, with a per-turn header (timestamp, repo,
model, device), the prompt, each numbered step, and the final `OUTCOME` / `ANSWER`. It is written by
`PromptTraceLogger` (thread-safe, append-only, local-only) and is the first place to look when a
prompt behaves unexpectedly.

---

## On-device models (Foundry Local)

Inference uses the **Foundry Local** SDK (`Microsoft.AI.Foundry.Local.WinML`), which manages
model download, hardware-appropriate execution providers, and an OpenAI-style chat client — all
locally.

- **CPU/NPU only.** The app filters model **variants** to `CPU` and `NPU` device types (via
  `ModelInfo.Runtime.DeviceType`) and **never** selects a GPU-exclusive variant.
- **Device preference + fallback.** It loads variants in the order set by `PreferredDevice`
  (default **CPU**), and **falls back to the next variant** if one fails to load — so, for
  example, a device whose NPU build is unusable transparently loads the reliable `generic-cpu`
  build.
- **Default chat model:** `qwen2.5-coder-7b` — a capable code model, recommended for reliable
  agentic edits. `qwen2.5-coder-1.5b` is available in the `Model` menu as a faster, lighter option;
  `phi-4-mini` / `phi-3.5-mini` are also offered.
- **Embedding model:** `qwen3-embedding-0.6b` (task `embeddings`, CPU, 1024-dim) powers the
  semantic index. It loads concurrently with the chat model and is served through the same
  Foundry Local CPU/NPU machinery. Configurable via `EmbeddingModelAlias`; set `SemanticEnabled`
  to `false` to disable semantic search entirely (falls back to trigram-only).
- First use of a model triggers a one-time local download; subsequent loads come from cache.

> To prefer the NPU (where its model build is known-good), set `"PreferredDevice": "NPU"` in
> `appsettings.json`.

---

## Chat memory & compaction

- Each repository has its **own** chat session, persisted to `chat.json`, so context is retained
  across restarts and never shared across repos.
- A running **token estimate** is tracked. When the context exceeds
  `ContextWindowTokens * CompactionThresholdRatio`, the oldest turns are **summarized on-device**
  into a rolling summary and dropped, keeping recent turns verbatim.
- Compaction can also be triggered manually (**Compact**), and **New** starts a fresh
  conversation for the current repo. The live workflow-step lines are transient UI and are not
  persisted.

---

## Tech stack

- **Runtime:** .NET 8.0, WPF (Windows desktop), target `net8.0-windows10.0.19041.0`, platforms
  **x64 + ARM64**, unpackaged (`WindowsPackageType=None`).
- **AI:** `Microsoft.AI.Foundry.Local.WinML` (on-device chat **and embeddings**), `OpenAI` (client types).
- **MVVM:** `CommunityToolkit.Mvvm` (`ObservableProperty`, `RelayCommand`,
  `NotifyCanExecuteChangedFor`).
- **Code graph:** `TreeSitter.DotNet` (native tree-sitter + bundled grammars for C/C++/C# and more)
  for symbol-aware, fully-local parsing.
- **Code viewer:** `AvalonEdit` (read-only, syntax highlighting, line numbers).
- **Markdown viewer:** `MdXaml` — renders Markdown to a read-only WPF FlowDocument, fully in-process
  (no browser/WebView), used for README and `.md`/`.markdown` tabs. Links are clickable (open in the
  default browser; in-page anchors jump within the document) and text is selectable. `MdXaml.Svg`
  adds SVG image support (e.g. shields.io badges); remote/raster images load when a network is
  available and degrade gracefully otherwise.
- **DI / logging:** `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging`
  (+ a private rolling file logger — no telemetry).
- **Persistence:** `System.Text.Json` (settings, per-repo trigram index, code graph & chat).

---

## Project structure

```
LocalCodingIntelligence/                 (repo root == project root)
├─ LocalCodingIntelligence.sln
├─ LocalCodingIntelligence.csproj
├─ App.xaml / App.xaml.cs                 DI bootstrap, global exception handling
├─ appsettings.json                       default model, budgets, thresholds, ignore globs
├─ app.manifest                           per-monitor DPI awareness
├─ Assets/
│  └─ app-icon.ico                        application icon
├─ Themes/
│  ├─ Light.xaml                          active light theme
│  └─ Dark.xaml                           alternative dark theme
├─ Models/                                AppSettings, ChatMessage/ChatSession, FileNode,
│                                         RepositoryState, ToolCall, SearchHit, ...
├─ Services/                              (see the Architecture table)
├─ ViewModels/                            MainViewModel, ChatViewModel, ExplorerViewModel, DocumentViewModel
├─ Views/                                 MainWindow, CodeDocumentView, ExplorerView, ChatView
├─ Converters/                            BoolToVisibilityConverter
└─ FileLoggerProvider.cs                  local rolling file logger
```

---

## Build & run

**Prerequisites**
- .NET SDK (8.0+; the repo builds cleanly with newer SDKs too).
- Windows 10/11 (x64 or ARM64).
- Visual Studio 2022 with the *".NET desktop development"* workload (for the IDE experience).

**Visual Studio**
1. Open `LocalCodingIntelligence.sln`.
2. Select the platform matching your machine (**x64** or **ARM64**).
3. Press **F5**.

**Command line**
```powershell
# from the repo root
dotnet build LocalCodingIntelligence.sln -c Debug -p:Platform=ARM64   # or -p:Platform=x64
dotnet build LocalCodingIntelligence.sln -c Release -p:Platform=x64
```

On first launch the app prompts for a repository folder. On subsequent launches it reloads the
last repo, its index, chat history, and open tabs.

---

## Configuration

`appsettings.json` (app defaults; copied next to the executable):

| Key | Default | Meaning |
|---|---|---|
| `DefaultModelAlias` | `qwen2.5-coder-7b` | Chat model loaded on startup. |
| `EmbeddingModelAlias` | `qwen3-embedding-0.6b` | Local embedding model for the semantic index. |
| `SemanticEnabled` | `true` | Enable the semantic index + hybrid fusion (false = trigram-only). |
| `SemanticMaxChunks` | `4000` | Cap on embedded chunks per repo (bounds build time/memory). |
| `SemanticMaxChunksPerFile` | `50` | Cap on chunks per file; large files use bigger windows so the whole file is still covered with bounded embeddings. |
| `SemanticChunkLines` / `SemanticChunkOverlap` | `40` / `8` | Chunk window size and overlap (lines). |
| `SemanticTopK` | `12` | Semantic candidates fused per query. |
| `SemanticEmbedBatch` | `32` | Chunks embedded per model call (throughput). |
| `RrfK` | `60` | Reciprocal Rank Fusion constant. |
| `PreferredDevice` | `CPU` | Device-variant preference: `CPU` (most reliable) or `NPU`. |
| `BuildCommand` | `""` | Optional custom build command; empty = auto-detect `dotnet build`. |
| `AlternateModelAliases` | list | Models shown in the `Model` menu. |
| `MaxFileBytes` | `1048576` | Files larger than this are not indexed. |
| `RagBudgetBytes` | `10240` | Max bytes of code context sent to the model per turn. |
| `MaxAgentIterations` | `8` | Upper bound on tool-loop steps per turn. |
| `ContextWindowTokens` | `8192` | Assumed model context window (drives compaction). |
| `CompactionThresholdRatio` | `0.65` | Fraction of the window at which history is compacted. |
| `IgnoreGlobs` | `.git, node_modules, bin, obj, .vs, Debug, Release, x64, ARM64, ...` | Directories/files excluded from the tree and both indexes (includes common build-output dirs). |
| `SkipIndexExtensions` | `.tlog, .obj, .pdb, .exe, .dll, .res, .png, ...` | File extensions never indexed (build artifacts, binaries, images). |

Per-user state lives in `settings.json` (last repo, selected model, open tabs, splitter/pane
state).

---

## Where data is stored

All under `%LOCALAPPDATA%\LocalCodingIntelligence\`:

```
settings.json                      global user settings
projects.json                      per-project registry: semantic status, timestamps, counts
logs/app-YYYYMMDD.log              local rolling log (no telemetry)
logs/prompt-trace.log              single combined per-prompt execution trace (all repos/sessions)
repos/<repoId>/
  ├─ index.json                    persisted trigram (lexical) index for that repo
  ├─ semantic.bin                  persisted embedding index + per-file fingerprints
  ├─ codegraph.json                persisted tree-sitter symbol graph (definitions + call edges)
  └─ chat.json                     that repo's chat history + rolling summary
```

`<repoId>` is a short hash of the repository's absolute path, so each repo is isolated.
Foundry Local caches downloaded models under your user profile
(`~/.LocalCodingIntelligence/cache/models/...`).

---

## Privacy

- **No cloud inference.** All model execution is on-device via Foundry Local.
- **No telemetry.** Logs are written locally only.
- **Egress is limited to:** Foundry Local's first-run download of the model and execution-provider
  packages, and — only when a rendered Markdown document references remote images (e.g. README
  badges) — fetching those image URLs for display. Everything else (indexing, retrieval, chat,
  code) runs offline; if the network is unavailable, remote images simply don't render.
