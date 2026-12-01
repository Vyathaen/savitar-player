# The public tracker

The inbox is where a report lands; this is where it becomes visible. A public issue tracker
lets someone with the same problem find it before filing, and gives every fix a permanent
address that the download page and the community server can link to.

**It holds no player code.** One repository, issues only: a README, the issue form beside this
file, and labels. Nothing of the player is uploaded here.

## One-time setup

1. Create a public repository `Vyathaen/savitar-player-reports` with **no** initial files.
2. Copy `ISSUE_TEMPLATE/bug-report.yml` into the repository at `.github/ISSUE_TEMPLATE/`, and add
   a one-paragraph `README.md` saying what the repository is for and pointing at the download page.
3. Add these labels: `bug`, `needs-info`, `confirmed`, `fixed`, `duplicate`, `wontfix`.
4. The dashboard's constant is already `REPORT_REPO = "Vyathaen/savitar-player-reports"` in
   `reporting/public/index.html`; change it there if the repository is named differently.

## How publishing works

Open a report in the dashboard and press **Publish an issue**. That:

- opens a prefilled new-issue page in the browser the dashboard is already signed in to — the
  Worker holds no token and the player holds no token;
- puts the description, version, platform, GPU and the report's inbox number in the body, with an
  HTML comment carrying the report id so an issue can be traced back to its report;
- copies the settings, the full log and the diagnostics to the clipboard, because a URL that long
  is refused; paste them inside the collapsed block at the end of the body;
- leaves the reporter anonymous. They never needed an account, and the issue is filed by you.

Screenshots are not published by that button: the picture is the reporter's film, and it goes
public only if you attach it yourself.
