# RSS JSON Feed Generator

This repository contains a scheduled .NET console application that builds and publishes JSON Feed 1.1 files from Google News search feeds or publisher index pages. The included configurations generate feeds for Reuters US and AppleInsider.

For each configured feed, the application:

1. Downloads the configured Google News RSS search, or captures the configured publisher index page through the same Agent360 browser path used for articles.
2. Resolves Google News links to their source articles, or asks the local model to select written article links from the index DOM.
3. Opens each article in Google Chrome through Agent360 Browser MCP and captures its rendered HTML.
4. Sends the cleaned HTML to a local LM Studio model, which extracts a structured JSON Feed item.
5. Merges new items with the existing feed while removing duplicates and preserving the configured feed depth.
6. Validates and atomically writes the JSON Feed file in the repository root.
7. Synchronizes tracked files from upstream, restores local feed changes, commits those feeds, and pushes them.

The process runs on the local schedule in `Generator/appsettings.json`. At startup, an interactive prompt also offers to run immediately.

## Requirements

- **macOS.** Automatic Chrome startup currently uses `/usr/bin/open`, so the application will reject other operating systems.
- **.NET 10 SDK.** Both the application and test project target `net10.0`.
- **Google Chrome.** Chrome renders source articles before their content is sent to the model.
- **Node.js and npm.** The application starts Agent360 with `npx --yes @agent360/browser-mcp@1.31.0`. The first run may download that package.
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

- Model: `qwen3.8-27b-mlx`
- Base URL: `http://127.0.0.1:1235`
- Endpoint: `POST /v1/chat/completions`
- Streaming responses enabled

Edit the `LMStudio` section in `Generator/appsettings.json` when using another model, port, or timeout:

```json
{
  "LMStudio": {
    "Model": "qwen3.8-27b-mlx",
    "BaseUrl": "http://127.0.0.1:1235",
    "UseReasoning": true,
    "ReasoningEffort": "low",
    "TimeoutMinutes": 60
  }
}
```

`BaseUrl` must be an absolute loopback URL. Remote model servers are intentionally rejected.
`UseReasoning` sends `reasoning_effort: "none"` when false, regardless of `ReasoningEffort`. When true, `ReasoningEffort` sends `low`, `medium`, or `xhigh`; setting it to `auto` omits `reasoning_effort` entirely so LM Studio uses the selected model's defaults. `auto` does not disable reasoning. Effort values are case-insensitive; blank values are invalid. Missing settings still default to enabled reasoning with `low` effort.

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

The application reads this file during startup. Startup fails when the file is missing, empty, invalid JSON, missing the `Github` object, or contains blank required values. Environment variables are not supported as a replacement.

Credentials are supplied to the non-interactive `git push` process through a temporary credential helper restricted to `github.com`. They are not written into generated feeds. Keep the token out of terminal output, logs, issue reports, and committed files.

### 4. Review feed configurations

Feed definitions live in `Generator/Configurations`. Every top-level `.json` file in that directory is loaded at startup. Invalid files are skipped and reported.

Each configuration supports these fields:

| Field | Purpose |
| --- | --- |
| `GoogleNewsUrl` | Absolute Google News RSS search URL. Required when `UseIndexPage` is false. |
| `BasePageUrl` | Absolute HTTP or HTTPS publisher index URL. Required when `UseIndexPage` is true. |
| `UseIndexPage` | Uses the publisher index instead of Google News for this configuration. Defaults to false. |
| `LatestCount` | Maximum article URLs to process. Must exceed zero. Index mode uses page order and processes all qualifying links if fewer are available. |
| `ExcludedHosts` | Optional host names to exclude from discovery and generated feeds. |
| `DestinationRssFilePath` | Output path. It must resolve directly into the repository root. |
| `FeedName` | JSON Feed title. |
| `FeedHomePageUrl` | Public home page for the source. |
| `FeedUrl` | Public URL of the generated feed. |
| `FeedIconUrl` | Absolute feed icon URL. |
| `FeedFaviconUrl` | Absolute feed favicon URL. |

To add another feed, copy an existing configuration, give it a unique filename, and update every field. Place its destination file directly in the repository root.

In index mode, the browser captures the rendered DOM without injecting page scripts. The index parser preserves all article cards and their surrounding labels, rather than applying the single-article content cleanup. The local model uses that context to exclude ads, sponsored promotions, social posts, community discussions, podcasts, standalone audio/video, navigation, and other non-article content. It can select only IDs assigned to actual HTTP(S) anchors on the publisher's host or its subdomains; relative URLs are resolved, fragments and duplicate URLs are removed, and `ExcludedHosts` still applies. The parser reads the first page only and does not follow pagination.

The working directory contains `Index.html` instead of `GoogleNews.xml`, followed by the same numbered `URLs.json` and article files. Index mode makes no Google News requests. Empty selections write an empty `URLs.json` and preserve the existing feed. Model or page-capture failures are reported for that configuration. Article merging and the existing minimum feed-depth validation still apply when fewer URLs are found.

### 5. Review the schedule

The `Schedule` array in `Generator/appsettings.json` controls recurring runs. Times use the computer's local time zone and the 24-hour `HH:mm` format:

```json
{
  "DayOfWeek": "Monday",
  "TimeOfDay": "08:00"
}
```

At least one schedule item is required. Duplicate entries and invalid day or time values stop startup.

### 6. Restore, build, and test

```shell
dotnet restore Generator/Generator.csproj
dotnet build Generator/Generator.csproj
dotnet test Generator.Tests/Generator.Tests.csproj
```

## Run

Start LM Studio's local server, then run:

```shell
dotnet run --project Generator/Generator.csproj
```

The application displays the next scheduled run and asks:

```text
Run immediately? [Y/N]
```

- Press `Y` to generate and publish immediately.
- Press `N` to wait for the next scheduled time.
- Press `Q`, `Escape`, or `Ctrl+C` to stop.

When input is redirected, the application skips the prompt and waits for the next scheduled run.

## Publishing warning

A publishing run treats the tracked upstream branch as authoritative for every file except the configured feed files. Before publishing, the application:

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

- Final JSON Feed files are written in the repository root.
- Per-run working files are recreated under `.temp/<configuration-name>`.
- Timing history is stored at `.temp/timings.json`.
- `.temp` is ignored by Git.
- Existing feeds are preserved when no articles succeed or a candidate feed fails validation.

## Troubleshooting

### LM Studio connection failures

Confirm that LM Studio is running, the configured model is loaded, and `Generator/appsettings.json` uses the same loopback port. The service must support streamed OpenAI-compatible chat completions.

### Chrome or Agent360 failures

Confirm that Google Chrome is installed in `/Applications`, and that `node`, `npm`, and `npx` are available on `PATH`. The first Agent360 launch may require npm registry access.

### Git push failures

Check `git remote -v`, `git branch -vv`, the token's repository permissions, and the configured Git username and email. The application disables interactive Git credential prompts and retries publishing three times. If all attempts fail, the local feed copies remain under `.git/generator-pending` for the next run.

### Feed files remain unchanged

The application preserves the existing feed when every article fails, the generated items are invalid, or the merged feed would contain fewer items than the existing feed depth. Review the console warnings and `.temp` working files for the affected configuration.
