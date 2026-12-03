# Regression coverage

Preserve existing user workflows when changing the extractor. Before changing UI or extraction behavior, read the changelog and the relevant regression tests.

- Add or update a regression test in the same pull request for every new or changed user-facing behavior. Reproduce bug fixes with a test where practical.
- Update the Windows CI workflow and its dependencies when introducing a new test suite or runtime dependency. Run the same checks locally where available.
- Treat existing feature checks as a compatibility contract. An intentional removal requires the user's explicit direction, a pull request explanation, and an updated changelog and feature check.
- Use synthetic or redacted test data. Keep operational PDFs, extracted records and OCR evidence out of Git and CI.
