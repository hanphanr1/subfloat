## Summary

<!-- What does this change do, and why? Link related issues (for example "Fixes #123"). -->

## Verification

<!-- Commands you ran and their results. -->

```text

```

## Checklist

- [ ] `dotnet format SubFloat.slnx --verify-no-changes` passes
- [ ] `tools/check-repo.sh` and `tools/check-notices.sh` pass
- [ ] Tests added or updated, and the test suite passes (`./build.ps1 -Task Test` or `make test`)
- [ ] No model weights, secrets, or files over 1 MB are committed
- [ ] `THIRD_PARTY_NOTICES.md` updated if dependencies or catalog entries changed
- [ ] Commit messages follow Conventional Commits
