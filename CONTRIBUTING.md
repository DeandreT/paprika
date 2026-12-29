# Contributing to paprika

Search [existing issues](https://github.com/DeandreT/paprika/issues) for the task first.
For a bug, describe the smallest packet and steps that reproduce it, what you
expected and what happened. For a behavior change, explain who needs it and
how their workflow would change. A short example helps when the choice affects
approval, access or delivery.

Keep each pull request focused on one outcome. Link `Fixes #N` when merging
would resolve the whole issue, or `Part of #N` when work remains. Explain what
changes for the user or API caller, why, and what you deliberately left alone.
Send unrelated cleanup separately.

## Work with disposable data

Use synthetic packets. Keep customer documents, extracted text, credentials,
private URLs and identifying details out of Git, issues and PR attachments.
Set `paprika__DataDirectory` to a fresh local directory before starting the API.
Use isolated test accounts and connectors. **Simulation controls classification;
an export can still write a real ZIP.** See [isolated operator scenarios](docs/development.md#isolated-operator-scenarios).

Use the .NET 10 SDK and Bun 1.4.5. On Windows, run `./scripts/dev.ps1 -Install`
from the repository root in PowerShell 7. For Linux or separate processes,
follow [the two-terminal setup](docs/development.md#run-in-separate-terminals).
Open `http://127.0.0.1:4200` and choose **Try demo packet** to explore review.
The demo uses fixed predictions. For intake changes, upload a synthetic packet
through the path you changed.

## Check the affected paths

Choose checks that exercise the change. From the repository root:

```sh
dotnet test server.Tests
python -m unittest discover -s tests -p 'test_*.py'
bun test tests/field-review.test.ts
```

For the Angular client, run `bun install --frozen-lockfile` in `client/`,
then `bun run typecheck` and `bun run build` there. For browser checks,
follow [the Playwright setup](docs/development.md#run-checks) in `tests/`.
With both servers running, try `bun run test reviewer-links.spec.ts` there
for a change to review links. For docs alone, check the rendered text, links,
paths and examples against the current tree.

## Show what you verified

Use the [PR template](.github/PULL_REQUEST_TEMPLATE.md). Keep the description
short and refresh evidence when later edits affect it.

- Name the affected client, API, worker, provider or package. Describe changes
  to requests, responses, stored revisions and existing data. For example, after
  a review edit, reopen the packet and check which revision can be exported.
- Summarize checks, results, skips and known gaps. For each runtime or integration
  you claim works, give the OS, browser or runtime, mode, action and observed
  result, including relevant failures. Distinguish local from shared sign-in and
  Simulation from Live. A mock response cannot establish provider behavior.
- For UI changes, attach before and after screenshots from the running app
  directly to the PR.
  Add a short recording for interactions such as moving pages. Show affected
  viewport sizes and error states. Explain any missing comparison. Inspect
  attachments for private data and keep evidence out of the branch.
- For performance claims, compare measurements using the same packet, environment
  and method. For accuracy claims, use [independent labels](docs/evaluation.md#ground-truth).
