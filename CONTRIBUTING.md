# Contributing to PostHog Unity SDK

Thank you for your interest in contributing to the PostHog Unity SDK! This document provides guidelines and instructions for development.

## Commit signing

This repo requires all commits to be signed. To configure commit signing, see the [PostHog handbook](https://posthog.com/handbook/engineering/security#commit-signing). Set `commit.gpgsign` to `true` in your git config so that every commit is signed, not only the ones you sign by hand.

## Development Setup

### Prerequisites

- [.NET SDK 9.0+](https://dotnet.microsoft.com/download) for building and testing
- [.NET SDK 10.0+](https://dotnet.microsoft.com/download) for formatting (`bin/fmt`); the pinned CSharpier version requires it
- Unity 2021.3 LTS or later (for testing in-editor)
- Git

### Getting Started

1. Clone the repository:

   ```bash
   git clone https://github.com/PostHog/posthog-unity.git
   cd posthog-unity
   ```

2. Run the bootstrap script to install dependencies:

   ```bash
   bin/bootstrap
   ```

## Project Structure

```text
posthog-unity/
├── com.posthog.unity/          # Unity package (main SDK)
│   ├── Runtime/                # SDK source code
│   ├── Editor/                 # Unity Editor integrations
│   └── Samples~/               # Example code
├── tests/
│   └── PostHog.Unity.Tests/    # Unit tests
├── bin/                        # Development scripts
│   ├── bootstrap               # Install dependencies
│   ├── fmt                     # Format code
│   └── test                    # Run tests
├── scripts/                    # Release scripts
│   └── bump-version.sh         # Sync version to platform files
├── .changeset/                 # Changeset files for versioning
└── .github/workflows/          # CI/CD pipelines
```

## Development Workflow

### Running Tests

Run all unit tests:

```bash
bin/test
```

Run tests with a filter:

```bash
bin/test --filter "FeatureFlag"
```

Run tests with verbose output:

```bash
bin/test --verbose
```

### Code Coverage

```bash
dotnet test tests/PostHog.Unity.Tests --settings tests/coverage.runsettings \
  --collect:"XPlat Code Coverage" --results-directory TestResults
```

The runtime sources are compiled directly into the test assembly, so the coverage
settings include that assembly while excluding test code and the generated test
entry point. Compare runs with the same settings and build configuration.
Coverage measures the .NET/Unity-stub build, not native Unity or WebGL execution.

### Formatting Code

Format all C# files:

```bash
bin/fmt
```

Check formatting without making changes (used in CI):

```bash
bin/fmt --check
```

The formatter uses:

- `dotnet format` for code style (block-scoped namespaces, etc.)
- [CSharpier](https://csharpier.com/) for whitespace formatting

`bin/bootstrap` and `bin/fmt` restore the CSharpier version pinned in
`.config/dotnet-tools.json`. Formatting uses that local tool, not a global
installation, so local checks and CI use the same version.

### Building

Build the SDK to verify it compiles:

```bash
bin/build
```

## Code Style

- Use block-scoped namespaces for C# 9 compatibility with Unity 2021.3; file-scoped namespaces require C# 10
- Follow C# naming conventions (PascalCase for public members, camelCase with underscore prefix for private fields)
- Add XML documentation comments for public APIs
- Keep methods focused and short
- Write tests for new functionality

## Public API changes

Public API is hard to change once it ships, so agree on it before writing the implementation. Our [SDK guidelines](https://posthog.com/handbook/engineering/sdks/guidelines) explain how we design it.

This section is for external contributors. PostHog maintainers (members of the PostHog GitHub org) agree on API shape in the PR itself, so they don't need a separate issue.

- **Before you start:** if you need something the SDK doesn't support and it would add or change a public option, method, or type, open an issue describing your use case. Wait for a maintainer to agree on the API shape there before you implement it. Context is more useful to us than code at this stage.
- **Already specified?** If a published [sdk-spec](https://github.com/PostHog/sdk-specs) defines the API, that's the agreement, so you don't need an issue.
- **Already have a PR open?** Don't stop or rewrite it. Call out the public API change at the top of the PR description, and link or open an issue so we can discuss the shape there.
- Check first whether an existing option or hook, such as `BeforeSend`, already covers the use case. We avoid offering two ways to do the same thing.
- If a reviewer suggests a different API on your PR, confirm it with them before re-implementing. Treat it as a question, not an instruction.

`bin/check-public-api --update` regenerates `api/PostHog.PublicAPI.Shipped.txt`, and CI runs `bin/check-public-api` to catch an outdated snapshot. A diff in that file means your change touches public API.

## Pull Request Guidelines

1. **Create a branch** from `main` with a descriptive name
2. **Write tests** for any new functionality
3. **Run tests and formatting** before submitting:

   ```bash
   bin/fmt && bin/test
   ```

4. **Keep commits clean** with clear, concise messages
5. **Update documentation** if you're changing public APIs

### PR Checklist

- [ ] All commits are signed (see [Commit signing](#commit-signing))
- [ ] Tests pass (`bin/test`)
- [ ] Code is formatted (`bin/fmt --check`)
- [ ] Documentation updated (if applicable)
- [ ] No breaking changes (or clearly documented if intentional)

## Testing in Unity

To test the SDK in a Unity project:

1. Open Unity Package Manager
2. Click "+" and select "Add package from disk"
3. Navigate to `com.posthog.unity/package.json`
4. The SDK will be imported into your project

## Releasing

Releases are managed through GitHub Actions. See [RELEASING.md](RELEASING.md) for the full release process.

## Getting Help

- Open an issue for bugs or feature requests
- Check existing issues before creating new ones
- Join the [PostHog community Slack](https://posthog.com/slack) for questions

## License

By contributing, you agree that your contributions will be licensed under the MIT License.
