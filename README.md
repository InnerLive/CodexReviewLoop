# Codex Review Loop

**Ask Codex to review its changes, fix the problems, and verify the result.**

Codex Review Loop checks the changes on your branch, corrects findings, and
runs your project's quality checks before committing accepted work. It repeats
the process until the required reviews are clean. A Critic helps the roles
improve their working practices; longer runs can also turn lessons learned
into useful project guidance.

## Run the .NET package

Keep the published directory together. Put it on your PATH or invoke the
executable by absolute path. You need Git, the installed and signed-in Codex
CLI, and the tools your project's checks use. The package includes its .NET
runtime. The application and test suite run without PowerShell. A project gate
or a Codex launcher written in PowerShell keeps its own interpreter requirement.

```text
reviewloop --help
reviewloop install
reviewloop ui
```

Installation is optional. It updates the two bundled agent skills and binds
them to this executable. Repeat after moving the package. Start a review only
on a trusted dedicated branch. From that project's directory use
`reviewloop run --repo .`.

**Version boundary.** Finish existing runs with their original installation.
Convert existing project profiles once before starting a new run. Read the
[package guide](docs/package.md) for builds, profile migration, supervision and
pause ownership. The [verification record](docs/parity/README.md) tracks the
scope of the port and outstanding platform evidence.

## Use it naturally

In the project where Codex has been working, just say:

> Run ReviewLoop for your changes.

Codex uses the current task to prepare the review and finds the tool through
the installed skill. You do not need to provide a path, name the skill, or
write a command. Existing compatible runs resume automatically.

New runs select a model tier from the command line, profile, personal setting,
or ChatGPT plan. Ask for Economy, Balanced, or Quality to select a tier for one
new run. [Configure model tiers](docs/configuration.md#model-tiers-and-speed).

The Architect keeps the overall goal and necessary work in view across rounds.
You can also start without describing a task: it first examines the changes,
commit messages and project documentation to clarify what the branch should achieve.

> [!WARNING]
> The loop runs unattended with approval and sandbox checks bypassed. It can
> change files and create commits. Start a new run on a dedicated branch with
> a clean working tree, and make sure your project's quality checks are configured.

The included [prompting skill](skills/prompting/SKILL.md) is used automatically
when you ask Codex to write or improve prompts, skills, or agent instructions.
No special invocation is needed. The [review-loop skill](skills/review-loop/SKILL.md)
handles preparing and running reviews when you ask for them.

## Optional working agreements

You can also give Codex a small set of general working agreements: preserve
your goals, keep solutions as small as they can reasonably be, and avoid
unnecessary work. Install them with:

```text
reviewloop install-agreements
```

The installer preserves your other instructions. Read the
[working agreements](docs/smallest-complete-work.md) before installing them.

## More detail when you need it

- [How reviews, fixes, and verification work](docs/how-it-works.md)
- [Project settings and quality checks](docs/configuration.md)
- [Running, resuming, and troubleshooting](docs/operations.md)
- [How Codex discovers skills](https://learn.chatgpt.com/docs/build-skills#where-codex-loads-local-skills)

For development, install the .NET 10 SDK and run `dotnet test tests/dotnet -c Release`.
The [package guide](docs/package.md) describes self-contained builds.

## License

Copyright 2026 InnerLive.

Codex Review Loop is licensed under the
[Apache License 2.0](LICENSE). Using the tool does not change the license of
the repository being reviewed.
