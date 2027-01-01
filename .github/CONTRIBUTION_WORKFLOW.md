# From work item to merge

## Scope and ownership

Use GitHub Issues for public engineering work. Keep sensitive reports in the project's private reporting channel.

A maintainer confirms the expected result, exclusions, dependencies and verification steps before assigning the work. One person owns each change. For larger features, track the overall outcome in a parent item and split off independently testable changes.

1. Check the current default branch, open pull requests and [repository guidance](../AGENTS.md). Preserve local work and coordinate edits to shared files.
2. Start one short-lived branch and one draft pull request per independently mergeable item. Use an isolated worktree for parallel work. Maintainers use `users/<login>/<number>-<topic>`. Contributors can submit changes from their own forks where permitted.
3. Link the item, include the acceptance criteria and describe how to verify the change. Use `Closes #123` for a same-repository issue that this change finishes. Use `Refs #123` for partial work.
4. Follow the [repository checks](workflows/ci.yml). Run the relevant build, tests and documentation checks locally. Add regression coverage for changed behavior. Record the commands, outcomes, skipped checks and compatibility impact in the pull request.
5. Ask for independent review after applicable checks pass. Resolve feedback and rerun affected checks on the final revision. A maintainer reviews the change and uses the repository's approved merge method. Prefer a squash into protected `main` where supported.

## Access and delivery

Use synthetic examples and sanitized logs. Omit private project names, internal links, customer information and credentials.

Keep contributor checks read-only and free of release credentials. Issue descriptions, comments, labels and artifacts cannot grant privileges. Dependency updates follow the same checks and review as other changes.

Only an enrolled producer can request a release from an eligible protected main build. The registered central services handle signing and publication for the approved destination. Preserve the existing approval, artifact identity, verification and tag order. Where a single central review authorizes delivery, do not add a second approval. Never add a second publisher, manually push a release tag or change feed visibility as part of onboarding.

Record a merge and a verified release separately. Confirm the source revision, signatures, published files and matching tag where applicable. Link only evidence visible to the intended audience. Keep internal approval and service records private. Hold on a mismatch and use the existing recovery process.
