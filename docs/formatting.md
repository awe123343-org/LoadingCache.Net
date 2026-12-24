# Formatting

Use the SDK in `global.json`, the JDK in `.sdkmanrc` and the Node version in
`.node-version`. The [hook configuration](../.pre-commit-config.yaml)
selects the files for each formatter.

```sh
fnm use
make install-tools
make install-hooks
make format-pre-commit
```

The manual stage runs on all tracked files. CI runs `./pre-commit.sh`
and fails if files differ from HEAD. The Kotlin hook stages its input
files. Review both staged and unstaged changes before committing.

| Tool             | Scope                                                                              |
| ---------------- | ---------------------------------------------------------------------------------- |
| CSharpier        | C# and .NET project files                                                          |
| ktfmt and ktlint | Kotlin and Gradle Kotlin scripts                                                   |
| Ruff             | Python lint, imports and formatting                                                |
| oxfmt            | Markdown, JSON, YAML, TOML and web files                                           |
| prek             | File endings, whitespace, conflicts and syntax checks                              |
| Roslyn           | Unused C# imports fail the build. `make format-dotnet-style` applies only IDE0005. |

To format selected files, pass their paths to `uvx prek run --files`.
Run `dotnet tool restore` before invoking `dotnet csharpier` directly.
On Windows use Git Bash with Make available.
