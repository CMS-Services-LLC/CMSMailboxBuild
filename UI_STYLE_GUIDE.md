# CMS UI Style Guide

> Kept in both the **CMS** and **CMSMailbox** repos (`UI_STYLE_GUIDE.md` at the root). When you change one, make the same change in the other. Paths below are relative to the folder that holds both repos.

**Rule (John, 2026-12-03):** every new feature or reworked screen in **CMS** or **CMSMailbox** uses the look and behavior below. These screens set the standard:
- File Details
- Record Details
- Dynamic Reports window header
- Assigned Tasks
- the Secure Mailbox message view

Don't invent a new look. If a design needs something this guide doesn't cover, ask John first, then add the answer here.

## Reference implementations (copy from these)

| Pattern | Where |
|---|---|
| Popup window: header, card, tabs, footer, More menu | `CMS/wwwroot/js/DynamicReports.js`: `DocumentDetails` (File Details), `DynamicRecordOptions` (Record Details) |
| Shared CSS and helpers | same file: `droEnsureStyles()`, `droEl()`, `droBtn()`, `droIcon()`, `fdStatusPill()` |
| Side panel that hides when narrow | same file: `fdSideNotes()` (File Notes beside the file) |
| Report window header buttons | same file: `.drWin` rules in `droEnsureStyles()` |
| Maintenance button (amber, icon + count) | same file: `.drMaint` in `droEnsureStyles()` + `drMaintBtn()` (Invalid Folders, Invalid City/State Name) |
| Section tabs, resizable + remembered window | `CMS/wwwroot/js/TrackTasks.js` (Assigned Tasks) |
| Mailbox screens, color variables, `@container` narrow layout | `CMSMailbox/wwwroot/index.html` (`--mbx-*` variables, `#messagePane`) |
| Secure email layout | the embedded template in both apps (see memory note on the New Secure Message email layout) |

In CMS, call `droEnsureStyles()` and reuse the `dro*` / `rd*` / `fd*` classes. Add new rules into `droEnsureStyles()` (prefixed by feature, e.g. `.fdSide`) instead of a separate stylesheet. In CMSMailbox, use the `--mbx-*` variables, never raw hex values.

## Look

**Font:** `"Segoe UI", Roboto, Arial, sans-serif`. Body text 14px, small and meta text 11–13px, card titles 17–20px. No ALL CAPS button text.

**Colors**

| Use | CMS | Mailbox |
|---|---|---|
| Window header (navy) | `#1f2943`, white text | logo header (`logo_1704.png`) |
| Text | `#1f2943` | `--mbx-text` `#1a2233` |
| Muted text | `#5a6780` / `#6b778c` | `--mbx-muted` `#5b6678` |
| Borders and dividers | `#d5dce6`, light `#e3e9f1` | `--mbx-border` `#dfe5ec` |
| Card and soft background | `#f3f6fa`, hover `#eef3f9` | `--mbx-hover` `#f1f4f7`, selected `--mbx-selected` |
| Selected tab | fill `#2f5f9e`, white text | `--mbx-accent` `#3d719c` |
| Primary action | `#3b6fb6` (header **Download** / **Save**) | `--mbx-accent` (steel-blue **Send**) |
| Add / create action | teal `#17877b` (e.g. **+ Add Note**) | n/a |
| Danger | red `#d9534f` outline, set apart by a divider | n/a |
| Maintenance (data needs fixing) | filled amber `#ffc83d`, border `#e0a100`, navy bold text, soft amber glow | n/a |

**Maintenance buttons (John, 2026-12-09):** a button that only appears because something in the data needs fixing (e.g. **Invalid Folders**, **Invalid City/State Name**) is a maintenance button, not a danger button.
- Filled amber with a warning-triangle icon, bold navy text and the number of items to fix in parentheses: `Invalid City/State Name (3)`. Count uses `#,##0`.
- In CMS: create it with `class=drMaint`, then call `drMaintBtn(id, label, count)` to set the label and count. Call it again when rows are fixed, and remove the button when the count reaches 0.
- Sits in the header between the normal buttons and `Close ×`. Show it only to users who can fix the items.
- Don't use red for these. Red stays for destructive actions.

**Status pills:** rounded, colored dot plus word.
- green **Current / Active / Approved**
- amber **Expiring / Pending**
- red **Expired / Declined**
- gray **Perpetual / Exempt / Inactive**

## Popup window anatomy (CMS)

1. **Header** (navy, 50px):
   - Left: `CMS | <Screen Name>`, using `droBrand` + `droHdrSep` + `droHdrTitle`.
   - Right: outlined white buttons `Pop Out`, then the filled primary, then `Close ×` (`droHdrBtn`, `droPrimary`).
   - Don't append the item name to the header. It goes on the card.
2. **Card** (`droCard`): icon, item name (bold, ellipsis), `Company | Folder/Type` sub-line, status pill on the right.
3. **Tabs** (`droTabs` / `droTab`): icon + label + count in parentheses, e.g. `Notes (3)`. Fill the selected tab.
4. **Panes** (`droPane`): only the tab body scrolls. The header, card, tabs and footer stay put.
5. **Footer** (`droFoot`):
   - The common actions as outlined `rdBtn` buttons with icons.
   - Destructive actions last, behind a `droFootSep` divider, as `rdBtn danger`.
   - Everything else in a **More ▾** menu on the right.
6. **Open on the most useful tab.** Files open on **File**, records on **Details**. Keep the tab across a Refresh, and reset it on Close.

## Behavior rules

- **Never fade or grey out unselected tabs or sections.** Grey means disabled. Highlight the selected one instead.
- Show an action only when the user may use it (same rules as the page's Actions menu). Don't show disabled buttons for permissions the user doesn't have.
- **Buttons:** a CMS label that would wrap in `blueButton` (roughly 12+ characters) uses `longblueButton`. This includes relabeled `xconfirm` buttons.
- **Size and responsiveness:**
  - Open at a comfortable size, clamped to the screen (`Math.min(w, innerWidth - 40)`).
  - Windows resize from every edge. Remember the size where users resize often, in localStorage.
  - Secondary panels (side notes, previews) respond to the **container's** width: use `ResizeObserver` or `@container`, not the screen width. Hide them below a threshold and bring them back when wide again.
  - A user-closed panel stays closed until the window closes, with a slim tab to reopen it.
- **Dates:**
  - Grids, reports and exports: `YYYY/MM/DD`, with `Perpetual` / `Exempt` as literal words.
  - Notes, messages and activity: `Dec 2, 2026 10:14 AM`.
  - Always local time. UTC values from the database get `Z` appended before parsing.
  - A date-only string is parsed as local, not UTC.
- **Numbers:** `#,##0` for amounts and counts. Leave IDs, zips, phones and codes as text.
- **Long text:** show the full text in detail views (the Notes grid's 100-character cut is only for grids). Ellipsis plus a `title` tooltip for names that can overflow.
- **Empty and loading states:** a short muted line ("Loading the file ...", "No notes on this file yet."), never a blank area.
- **Wording:** plain words for non-technical users. Product name is **CMS** (Compliance Made Simple), never CMSNeo / CMS NEO.

## Code safety (lessons learned)

- Before naming a new global JS function, grep **every** script `_Layout` loads. A later file with the same name silently overwrites yours (the File Details "err" bug). Prefix new globals by feature (`fd…`, `dro…`, `tt…`).
- `droBtn` is a marker class in the report view. Use `rdBtn` for buttons.
- `~` turns into `=` only inside `dyn()` / `PopUpOpt` strings. Direct JS URLs use `=` (the Download bug).
- Build text with `textContent`, never `innerHTML`, for anything that comes from the database.
- Keep file encodings as they are: UTF-8 BOM + CRLF for CMS JS, and run `node --check` after edits.

## Process

- Build it on a local preview page first and **show John screenshots, wide and narrow, before publishing to QA**.
- John's mockups set direction, not exact pixels. Map them onto this guide's components and point out anything that doesn't fit.
