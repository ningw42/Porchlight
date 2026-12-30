# Repository Conventions

- Every commit in this repository must follow [Conventional Commits 1.0.0](https://www.conventionalcommits.org/en/v1.0.0/). Use `type: description` or `type(scope): description`, for example `feat(ui): add machine selector`. Mark breaking changes with `!` before the colon or a `BREAKING CHANGE:` footer.
- Use the `git gh` alias when `gh` is missing or unauthenticated.
- Build and test only for the host’s native architecture, without emulation. Require native validation on both ARM64 and x64 before merging a PR only when explicitly requested or specified as a merge gate.

# Engineering Principles

- Do not preserve backward compatibility. Remove obsolete paths instead of adding compatibility layers, fallbacks, or migrations.
- Choose the simplest implementation that fully meets the current requirements. Avoid speculative abstractions, configuration, and indirection.
- Grow the system in layers. Start from the smallest version that works end to end, and add each new capability on top of a product that already works. Never trade a working product for unfinished complexity.
- Keep components modular and concerns clearly separated.
- Prefer established, well-maintained libraries when they reduce overall complexity or improve reliability. Do not reimplement common functionality without a clear reason.
- Lean on the dependencies already in the project before writing your own implementation or adding packages. Do not assume a library lacks a capability without checking its documentation and types.
- Make architectural decisions for the long term. Do not accept a stopgap that only works for now and is meant to be replaced later.

# Documentation

- Keep the README focused on users and the architecture overview.
- Put module guidance in the nearest `AGENTS.md`. Link to standalone guides for procedures; leave implementation details to the code.
- Every non-root `AGENTS.md` uses exactly two top-level sections, in order:
  - `# Invariants` — Guarantees that must survive implementation changes.
  - `# Current decisions` — Current architectural choices and their rationale, not permanent constraints.
- Group local topics under `##` headings. Prefer short bullets and omit obvious facts discoverable from source.
- Use a Mermaid diagram only when it explains the idea more clearly than bullets.

# Architecture

- For multiplexer, terminal session, attachment, surface, view, and Backstage terminology, see [GLOSSARY.md](GLOSSARY.md).
- For replacement terminal boundaries, module responsibilities, or Ghostty and renderer work, see [ADR-0001](docs/adr/0001-terminal-surface.md).
- For GUI-shell to multiplexer-backend seams, backend adapters (`herdr-core`, `rex`), or multiplexer domain invariants, see [ADR-0002](docs/adr/0002-multiplexer.md).
- For main-window user operations, shortcut bindings and UI capabilities, see [ADR-0003](docs/adr/0003-window-operations.md).
- For terminal migration stages, the standalone development host, or `TermControl` retirement, see the [Terminal Surface roadmap](docs/roadmaps/terminal-surface.md).
- For multiplexer migration stages and `herdr-core` parity checks, see the [Multiplexer roadmap](docs/roadmaps/multiplexer.md).

# UI Design Principles

- Avoid unnecessary secondary labels and descriptions. Let the layout do the explaining.
