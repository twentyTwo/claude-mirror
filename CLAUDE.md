# CLAUDE.md

## Branch workflow

Never make changes directly on `main`. Every feature or bug fix gets its own branch, created from an up-to-date `main`, before the first file is edited. This applies in new conversations and in resumed ones: when a resumed conversation moves on to a new task, that task gets a new branch too.

Before editing anything for a feature or fix:

1. Check the current branch and working tree with `git status`.
2. If the current branch already belongs to this exact task, keep working on it.
3. Otherwise, start a new branch from the latest `main`:
   ```
   git switch main
   git pull --ff-only
   git switch -c <branch-name>
   ```
4. Do all of the task's work and commits on that branch.

Branch names are a short kebab-case description of the task, with no prefix, matching the existing branches (`dashboard-30-days`, `theme-light-dark`). For example, `weekly-usage-export` for a feature or `title-bar-toggle-overlap` for a fix.

Rules:

- One task per branch. An unrelated request made mid-conversation gets its own new branch from `main`, not a commit on the current one.
- If the working tree has uncommitted changes that are not part of the new task, stop and ask what to do with them. Do not stash, discard, or carry them onto the new branch without being told to.
- If `git pull --ff-only` fails (offline, or local `main` has diverged), say so and ask before branching from a stale or diverged `main`.
- Do not merge into `main`, push, or delete branches unless asked.
- Questions, explanations, and read-only investigation need no branch.
