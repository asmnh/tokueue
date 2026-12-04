# Working on Tokueue

- Use test-driven development. Write a failing test for each behavior change, implement the smallest change that passes, then refactor with the suite green.
- Require full unit test coverage of handwritten application logic, including failure paths. Put the tests in the matching project under `tests/`. Cover persistence and host wiring with integration tests against real PostgreSQL. Empty project stubs need no placeholder tests.
- Keep dependencies and complexity to a minimum. Reuse the platform and existing packages. Add abstractions only when a current caller needs them.
- Assume exactly one long-running application instance. Keep ephemeral state in process memory. Store all state that must survive a restart in PostgreSQL. PostgreSQL is the only backing service, including for any durable queueing needs.
- Keep configuration defaults in files. Allow runtime settings and database-backed overrides for mutable configuration. The database connection must be configurable before the database is opened. Keep secrets out of source control.
- Keep `Tokueue.InferenceClient` independent of all other solution projects. Backend adapters depend on that contract.
- Commit EF Core migrations with model changes. Apply pending migrations before the API accepts traffic. Run the solution tests with a Docker-compatible engine available.
