# Test isolation

- Transport tests and ordinary GUI smoke suites use private fake gateways. They must work without a running HerdR core.
- Disable Windows notifications in every desktop launcher, or redirect background delivery to a fixture-owned JSONL file. Tests must not post live toasts or write notification COM registration.
- Real-core coverage is opt-in. Read terminal contents or send input only to the fixture the test created.
- Verify fixture identity on the original pipe before selection and cleanup; an address alone is not proof of ownership.

# Running tests

- For unit tests, desktop suite selection, or the real-core attach check, use the [test guide](TESTING.md).
