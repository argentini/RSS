# RSS JSON Feed Generator

This repository contains a scheduled .NET console application that builds and publishes JSON Feed 1.1 files from Google News search feeds or publisher index pages. The included configurations generate feeds for Reuters US and AppleInsider.

Fresh runs process configurations in two passes:

1. **Download and clean HTML.** For every configuration, load the Google News RSS feed or publisher index, discover article URLs, and capture and clean the article HTML through Agent360. Save the source page, `URLs.json`, and numbered HTML files under `src/.temp/<configuration-name>`. Index link discovery still uses the local model during this pass.
2. **Parse saved articles and build feeds.** After the download pass finishes across all configurations, read the cleaned HTML from disk, extract article JSON through LM Studio, and merge and validate each final feed in repository `feeds/`. A failed configuration does not prevent the remaining configurations from running.

The application then synchronizes tracked files from upstream, restores local feed changes, commits the feeds, and publishes them once after all configurations have been processed. Cancellation stops before publishing and leaves downloaded files available to finish later.

The console shows separate pass headings, the current feed and article counts, saved-HTML status, elapsed times, and estimated remaining times. Interactive terminals show spinners and progress bars while work is running. Finishing a saved run skips the download pass and excludes that work from its time estimate.

At startup, a menu lets you run once, run on the local schedule in `src/Generator/appsettings.json`, or run either step separately.

## Requirements

- **macOS.** Automatic Chrome startup currently uses `/usr/bin/open`, so the application will reject other operating systems.
- **.NET 11 SDK.** Both the application and test project target `net11.0`; `Generator.slnx` includes both projects.
- **Google Chrome.** Chrome renders source articles before their content is sent to the model.
- **Node.js and npm.** The application starts Agent360 with `npx --yes @agent360/browser-mcp@latest`. Starting a browser session may download a newer server compatible with the Chrome extension.
- **LM Studio.** A loaded model and a running local, OpenAI-compatible chat-completions server are required.
- **Git.** The current branch must have an upstream branch, push remote, and configured commit identity.
- **GitHub credentials.** A username and personal access token with permission to push this repository are required.
- **Internet access.** The application contacts Google News, configured article sites, npm when needed, and the Git remote.

## Setup

### 1. Clone the repository

```shell
git clone https://github.com/argentini/RSS.git
cd RSS
```

If needed, configure the identity used for generated commits:

```shell
git config user.name "Your Name"
git config user.email "you@example.com"
```

Confirm that `origin` points to a repository where your credentials can push:

```shell
git remote -v
```

### 2. Configure LM Studio

Install LM Studio, download and load the configured model, then start its local server. The default settings expect:

- Model: `qwen4-35b-a3b-splash`
- Base URL: `http://127.0.0.1:1235`
- Endpoint: `POST /v1/chat/completions`
- Streaming responses enabled

Edit the `LMStudio` section in `src/Generator/appsettings.json` when using another model, port, or timeout:

```json
{
  "LMStudio": {
    "Model": "qwen4-35b-a3b-splash",
    "BaseUrl": "http://127.0.0.1:1235",
    "UseReasoning": true,
    "UseArticleSchema": false,
    "UseCavemanPrompt": false,
    "MaxOutputTokens": 4096,
    "ReasoningEffort": "auto",
    "TimeoutMinutes": 60
  }
}
```

`BaseUrl` must be an absolute loopback URL. Remote model servers are intentionally rejected.
`UseReasoning` sends `reasoning_effort: "none"` when false, regardless of `ReasoningEffort`. When true, `ReasoningEffort` sends `low`, `medium`, or `xhigh`; setting it to `auto` omits `reasoning_effort` entirely so LM Studio uses the selected model's defaults. `auto` does not disable reasoning. Effort values are case-insensitive; blank values are invalid. Missing settings still default to enabled reasoning with `low` effort.

Article extraction sends numbered source blocks instead of asking the model to reproduce the article. The model returns `block_ids`; the application copies source text, links, images and captions in source order. Every required source block must be selected. Discovery uses standard article semantics, tokenized layout hints, prose density and link density rather than publisher-specific selectors. Ambiguous blocks retain headings, surrounding labels and page context for model classification. Long prose is retained even when its labels resemble boilerplate. Strong article metadata takes precedence; weak page-wide headings and unrelated dates remain context for model judgment. Standard JSON-LD article metadata is preserved before scripts are removed, including linked authors in metadata graphs. Reporting and writing credits supply writers when needed; editing credits and locations are excluded.

`UseArticleSchema` controls the first article request (default `false` for the configured model). A rejected response gets one retry with the opposite schema mode and corrective instructions. `UseCavemanPrompt` controls the `/caveman` system prefix (default `false`); it does not permit shortening or rewriting article text. `MaxOutputTokens` is a positive output budget shared by article and index requests (default `4096`). Runaway repeated characters, failed finish reasons and streams lacking completion are rejected, with partial replies retained. After both article requests fail, a confidently identified article body can be copied directly when source metadata is sufficient and no ambiguous blocks remain. Other failed extractions remain skipped.

After each run, Generator attempts to unload the configured model, including when the run fails or is cancelled. Cleanup uses LM Studio's native [`GET /api/v1/models`](https://lmstudio.ai/docs/developer/rest/list) and [`POST /api/v1/models/unload`](https://lmstudio.ai/docs/developer/rest/unload) endpoints and has a separate 15-second deadline. Cleanup failures produce a warning without changing the run's result.

`LMStudio:Model` can match a loaded instance ID or a model key with exactly one loaded instance. Other model instances are left loaded; ambiguous model keys produce a warning. Enable LM Studio's [Just-in-Time model loading](https://lmstudio.ai/docs/developer/core/ttl-and-auto-evict) and use a downloaded model's key so the next scheduled run can reload it automatically. Already unloaded models require no action. Forced process termination cannot run cleanup.

### 3. Add GitHub credentials

Create `Credentials.json` in the repository root:

```json
{
  "Github": {
    "UserName": "your-github-username",
    "PersonalAccessToken": "your-token"
  }
}
```

`Credentials.json` is ignored by Git. Never commit this file or share its token. The token must allow Git pushes to the configured repository.

#### `Credentials.json` specification

The file must be named exactly `Credentials.json` and placed directly in the repository root. Property names are case-sensitive.

| JSON path | Type | Required | Rules |
| --- | --- | --- | --- |
| `Github` | Object | Yes | Must contain the GitHub credential fields. |
| `Github.UserName` | String | Yes | Must contain a non-whitespace GitHub username. |
| `Github.PersonalAccessToken` | String | Yes | Must contain a non-whitespace token permitting pushes to this repository. |

The application reads this file after you select a run mode. The run fails when the file is missing, empty, invalid JSON, missing the `Github` object, or contains blank required values. Environment variables are not supported as a replacement.

Credentials are supplied to the non-interactive `git push` process through a temporary credential helper restricted to `github.com`. They are not written into generated feeds. Keep the token out of terminal output, logs, issue reports, and committed files.

### 4. Review feed configurations

Feed definitions live in `src/Generator/Configurations`. Every top-level `.json` file in that directory is loaded at startup. Invalid files are skipped and reported.

Each configuration supports these fields:

| Field | Purpose |
| --- | --- |
| `GoogleNewsUrl` | Absolute Google News RSS search URL. Required when `UseIndexPage` is false. |
| `BasePageUrl` | Absolute HTTP or HTTPS publisher index URL. Required when `UseIndexPage` is true. |
| `UseIndexPage` | Uses the publisher index instead of Google News for this configuration. Defaults to false. |
| `LatestCount` | Maximum article URLs to process. Must exceed zero. Index mode uses page order and processes all qualifying links if fewer are available. |
| `ExcludedHosts` | Optional host names to exclude from discovery and generated feeds. |
| `ExcludedPathPrefixes` | Optional URL paths to exclude, including their descendants. AppleInsider excludes `/topic/`. Exclusions also apply to saved articles and prior feed items. |
| `DestinationRssFilePath` | Output path relative to `src/Generator`, or absolute. It must resolve directly inside the repository `feeds/` folder; for example, `../../feeds/ReutersUS.json`. |
| `FeedName` | JSON Feed title. |
| `FeedHomePageUrl` | Public home page for the source. |
| `FeedUrl` | Public URL of the generated feed. |
| `FeedIconUrl` | Absolute feed icon URL. |
| `FeedFaviconUrl` | Absolute feed favicon URL. |

To add another feed, copy an existing configuration, give it a unique filename, and update every field. Place its destination file directly inside the repository `feeds/` folder, and include `/feeds/` in its public `FeedUrl`.

In index mode, the browser captures the rendered DOM without injecting page scripts. The index parser preserves all article cards and their surrounding labels, rather than applying the single-article content cleanup. The local model uses that context to exclude ads, sponsored promotions, social posts, community discussions, podcasts, standalone audio/video, navigation, and other non-article content. It can select only IDs assigned to actual HTTP(S) anchors on the publisher's host or its subdomains; relative URLs are resolved, fragments and duplicate URLs are removed, and `ExcludedHosts` still applies. The parser reads the first page only and does not follow pagination.

Generator-issued feed requests, link lookups, and browser navigations share a minimum five-second gap. The gap starts when the previous request completes or fails, including across configurations. The first request starts immediately. Waiting is cancellable.

An HTTP 429 retries the same request after waits of 30, 60, 90, and 300 seconds. A fifth 429 aborts that feed and continues with the next configuration. Browser 429 detection uses network status when the Agent360 extension exposes it.

Step 1 prefers each page's declared canonical URL. Pages without one use their source URL with known tracking parameters removed. Invalid or duplicate article URLs are skipped. Capture continues until `LatestCount` distinct articles are saved or the source runs out. `URLs.json` records only successful captures. The console reports any shortfall.

The working directory contains `Index.html` instead of `GoogleNews.xml`, followed by the same numbered `URLs.json` and article files. Index mode makes no Google News requests. Empty selections write an empty `URLs.json` and preserve the existing feed. Model or page-capture failures are reported for that configuration. Article merging and the existing minimum feed-depth validation still apply when fewer URLs are found.

### 5. Review the schedule

The `Schedule` array in `src/Generator/appsettings.json` controls recurring runs. Times use the computer's local time zone and the 24-hour `HH:mm` format:

```json
{
  "DayOfWeek": "Monday",
  "TimeOfDay": "08:00"
}
```

At least one schedule item is required. Duplicate entries and invalid day or time values stop startup.

### 6. Restore, build, and test

```shell
dotnet restore Generator.slnx
dotnet build Generator.slnx
dotnet test Generator.slnx
```

## Run

Start LM Studio's local server, then run:

```shell
dotnet run --project src/Generator/Generator.csproj
```

At launch, press Enter for **All**, or enter a listed configuration number and press Enter. The choice applies to every run until you quit, including scheduled runs. Press `Q` or `Escape` at the scope prompt to quit.

The **RSS Generator v1.2** menu then lets you choose how to run. The version comes from the application assembly metadata generated by the project file's `Version` setting.

```text
1. Run once
2. Run on schedule
3. Run step 1: HTML prep
4. Run step 2: Build RSS feed
Any other key quits.
```

- Press `1` to generate and publish once, then return to the menu.
- Press `2` to wait for the next configured time and keep running on schedule.
- Press `3` to run step 1 for the selected scope, then return to the menu. This discovers article URLs, downloads and cleans their HTML, and saves the source pages, `URLs.json`, and numbered HTML files under `src/.temp/<configuration-name>`. It recreates each working directory, performs no article JSON extraction or feed building, and makes no Git calls. The status summary reports prepared feeds and saved HTML files; its ETA includes only HTML prep. Publisher index discovery still uses the local model to select article links.
- Press `4` to run step 2 and publish the resulting feeds, then return to the menu. This reads `src/.temp/<configuration-name>/URLs.json`, checks saved JSON against available source text, writers and dates, reuses valid items, and converts the remaining numbered HTML files into JSON before building the final feeds. It preserves the working files and starts no browser or downloads. Missing or invalid article JSON is retried from saved HTML; missing HTML is reported and skipped. Missing or invalid saved URL files are reported per configuration. Existing feed validation and merge rules still apply.
- Press any other key at the menu to quit. During a run or while waiting, press `Q`, `Escape`, or `Ctrl+C` to stop.

When input is redirected, the application displays the scope choices and quits without starting work.

## Publishing warning

A publishing run treats the tracked upstream branch as authoritative for every file except the feed files in the selected scope. Before publishing, the application:

1. Saves changed configured feeds under `.git/generator-pending`.
2. Fetches the current branch's configured remote.
3. Hard-resets all tracked files to the upstream branch.
4. Restores the saved local feed files.
5. Stages and commits only configured feed paths.
6. Pushes up to three times.
7. Fetches again and verifies the remote contains the published commit.

Tracked local code changes and local-only commits are discarded during this synchronization. Configured local feed changes win over remote feed versions. Untracked files remain untouched; publishing stops before reset when an upstream file would collide with an untracked non-feed path.

Pending feed copies are deleted only after remote verification succeeds. Failed or interrupted publishing leaves them available for restoration before the next generation run. The application also stops when another merge, rebase, cherry-pick, revert, or bisect operation is active.

Run the application only from the intended repository, branch, and remote.

## Generated data

- Final JSON Feed files are written in the repository `feeds/` folder; the folder is created when needed.
- Full runs and step 1 recreate working files under `src/.temp/<configuration-name>`; step 2 preserves and reuses them.
- Timing history is stored at `src/.temp/timings.json`.
- Saved Google News article HTML includes feed headline and publication metadata as backup `<meta>` elements. The `URLs.json` format stays unchanged, and step 2 can use these backups without downloads.
- Each downloaded article has `NN.raw.html` for its rendered capture and `NN.html` for cleaned HTML. Existing saved runs remain usable without raw captures. Cleanup removes related-story cards, promotions, hidden labels and page attributes while preserving bylines, timestamps and captions; retained links and image URLs are resolved against the article URL.
- Strong source metadata supplies titles, dates and writers before model values. Feed titles/dates remain backups when article fields are missing. Dates without explicit timezones are not guessed. Invalid optional tags are removed.
- `NN.cache.json` records the source hash, extraction version and selected block IDs. This preserves semantic decisions when unfamiliar layouts contain both reporting and ancillary content. Saved items are checked for canonical URLs, ordered source content, known writers and source dates. Changed hashes, old rules or failed checks trigger extraction from saved HTML. Legacy cached JSON is checked before receiving a stamp. A valid cached item without source HTML remains usable with a warning that content checks are unavailable.
- Every rejected model reply is saved under `src/.temp/failures/<configuration>/<run>/`, with its URL, attempt, mode, validation error, finish reason, source hash and model settings. Failure snapshots include the exact saved source HTML and its raw capture when available. `NN.outcome.json` distinguishes saved, recovered, reused and skipped articles; an extraction used outside the runner can also record `extracted` before persistence. Rejected replies can precede successful recovery. Full runs and step 1 preserve these logs; remove old run folders when no longer needed.
- `src/.temp` is ignored by Git.
- Existing feeds are preserved when no articles succeed or a candidate feed fails validation.

## Troubleshooting

### LM Studio connection failures

Confirm that LM Studio is running, the configured model is loaded, and `src/Generator/appsettings.json` uses the same loopback port. The service must support streamed OpenAI-compatible chat completions.

### Chrome or Agent360 failures

Confirm that Google Chrome is installed in `/Applications`, and that `node`, `npm`, and `npx` are available on `PATH`. The first Agent360 launch may require npm registry access.

Before and after each run, Generator closes the tabs owned by its browser MCP session, removing their Chrome control group when its last tab closes. A new connection also clears any tabs the MCP session recovered before downloading pages. Cleanup also runs after errors and cancellation, with separate 10-second deadlines for closing tabs and disconnecting the session. Failures produce warnings without changing the run's result. Feed-only runs do not start a browser session. Other sessions' groups are left alone; old groups that MCP cannot identify as owned by Generator require manual cleanup. Forced process termination cannot run cleanup.

### Git push failures

Check `git remote -v`, `git branch -vv`, the token's repository permissions, and the configured Git username and email. The application disables interactive Git credential prompts and retries publishing three times. If all attempts fail, the local feed copies remain under `.git/generator-pending` for the next run.

### Feed files remain unchanged

The application preserves the existing feed when every article fails, the generated items are invalid, or the merged feed would contain fewer items than the existing feed depth. Review the console warnings and `src/.temp` working files for the affected configuration.
