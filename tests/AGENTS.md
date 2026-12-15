# Test isolation

- Transport tests and ordinary GUI smoke suites use private fake gateways. They must work without a running HerdR core.
- Use `--no-notifications` or `--notification-log` with a fixture-owned JSONL file in every desktop launcher. Tests must never play live chimes, post Windows toasts, or write notification COM registration.
- Real-core coverage is opt-in. Read terminal contents or send input only to the fixture the test created.
- Verify fixture identity on the original pipe before selection and cleanup; an address alone is not proof of ownership.

# Running tests

- For unit tests, desktop suite selection, or the real-core attach check, use the [test guide](TESTING.md).
