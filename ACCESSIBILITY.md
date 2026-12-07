# Accessibility

Nimbus replaces parts of your Windows desktop (the menu bar, dock, window switching and launcher), so a barrier in Nimbus can get in the way of everyday computer use. We want people who use a keyboard, a screen reader, magnification, high contrast, or any other way of working to be able to use Nimbus and to contribute to it.

This document explains what we aim for, what we know doesn't work yet, and how to tell us when something is in your way. It is written for people who have just run into a problem, so it avoids jargon where it can.

## Priorities

Nimbus has not had a formal accessibility evaluation. We do not claim conformance with any standard. Treat everything below as a goal, not a guarantee.

What we work toward, roughly in this order:

1. **Keyboard use.** Everything you can do with a mouse should also be possible from the keyboard, and you should always be able to see where the focus is.
2. **Screen reader support.** Controls should have meaningful names and roles so that Narrator and other screen readers announce them correctly.
3. **Readable and adjustable visuals.** Text should stay legible at different sizes and in light and dark themes, and information should never depend on color alone.
4. **Respecting your system settings.** Text size, contrast themes, and reduced-motion preferences set in Windows should be honored where Nimbus draws its own interface.
5. **Plain language.** Labels, messages and settings should be easy to understand, and available in the languages Nimbus supports.

## Contributor expectations

If you change anything the user sees or interacts with, please check the following before opening a pull request:

- Can you reach and operate it using only the keyboard, in a sensible order, with a visible focus indicator?
- Does every control have an accessible name? In WPF this means setting `AutomationProperties.Name` on icon-only buttons and other controls without readable text.
- Does it still read clearly with Windows high contrast themes and in both light and dark mode?
- Does it avoid conveying meaning through color alone, and avoid motion that can't be turned off?
- Have you tried it with Narrator (Win + Ctrl + Enter) for anything new or significantly changed?

In your pull request, say what you checked and how (for example "keyboard only, Narrator on Windows 11"). For visual changes, a short note on how it looks in a contrast theme is enough. If you couldn't test something, say so. That is fine and helps reviewers. The pull request template has a place for this.

We do not currently run automated accessibility checks in CI. Manual checks are the baseline.

## Reporting accessibility issues

If Nimbus is hard or impossible to use for you, please tell us. You do not need to explain anything about yourself or your circumstances.

- **Open an issue:** <https://github.com/suelioalencar/Nimbus/issues/new/choose>. Mention "accessibility" in the title.
- **Not comfortable with GitHub?** Start a post in [Discussions](https://github.com/suelioalencar/Nimbus/discussions) or contact the maintainer through the profile at <https://github.com/guruswarupa>.

Helpful details, if you can share them (none are required):

- What you were trying to do
- What happened instead
- Your Windows version and Nimbus version (Settings → About)
- Any assistive technology you use, such as Narrator, NVDA, JAWS, Magnifier, or voice control
- A screenshot or recording, if that is easy for you

A short, rough report is better than none. We will ask follow-up questions if we need them.

### Severity

Maintainers will set the severity when sorting through reports. You don't need to.

| Level | What it means | Example |
| --- | --- | --- |
| **Blocker** | A task can't be done at all with some ways of working | A menu can't be opened from the keyboard |
| **Major** | The task is possible but needs a difficult workaround | A button is announced as just "button", so you must guess its purpose |
| **Minor** | An annoyance that doesn't stop the task | Focus outline is faint on one theme |

### How we respond

Nimbus is maintained by a small team, so we can't promise fixed deadlines. What we do commit to:

- We will read every accessibility report and reply to say we've seen it.
- We will label it so it's easy to find and tell you if we can't reproduce it or need more information.
- Blockers get priority over new features. If we can suggest a workaround in the meantime, we will.
- When a fix is ready, we'll ask you to try it if you're willing, and we will say in the release notes when it ships.
- If we decide not to fix something, we'll explain why.

## Ownership and maintenance

The project maintainer ([@guruswarupa](https://github.com/guruswarupa)) is responsible for accessibility, including triaging reports, reviewing contributions for accessibility, and keeping this document accurate. We review this document when we publish a major release or whenever a known limitation is fixed or discovered. If maintainership changes, this responsibility passes to the new maintainer, and this section will be updated with their name.

## Supported environments

Nimbus runs on **Windows 10 and Windows 11**.

We have not systematically tested Nimbus with assistive technology, so we can't list combinations we've verified. The ones we aim to support are:

- **Keyboard** navigation
- **Narrator**, built into Windows
- Other Windows screen readers such as **NVDA** and **JAWS** (not yet tested)
- **Magnifier** and Windows text size settings
- **High contrast** themes
- **Voice access** and speech recognition (not yet tested)

If you use one of these and find a problem, please report it. Reports from real use are the most valuable testing we get.

## Known limitations

Because we haven't done a full evaluation yet, this list is incomplete. What we know so far:

- **Screen reader labels are patchy.** Most custom controls (the dock, menu bar items, and many icon-only buttons) have not been given explicit accessible names, so a screen reader may announce them without a useful description.
- **Keyboard access is incomplete in some places.** Features built around the mouse, such as dragging menu bar items to rearrange them, dragging windows to snap them, and hovering over the dock, may not have an equivalent keyboard route yet.
- **Contrast themes are not fully verified.** Nimbus draws its own interface, so some elements may not follow Windows high contrast colors.
- **Motion.** Nimbus uses animations and visual effects such as blur and transparency. Not all of them can be turned off separately yet.
- **Desktop widgets never take the keyboard focus,** so you can't tab to them. Add, remove, resize and reset them from Settings → Desktop & Stage, which works with the keyboard. Each widget has a screen reader name that includes what it shows (for example the time, or the battery level).
- **The Shelf can be used entirely from the keyboard.** Open it with a shortcut you set ("Show or hide the Shelf"), then `Ctrl` + `V` adds files you copied, the arrow keys move through the list, `Enter` opens, `Ctrl` + `C` copies, `Delete` removes a file from the Shelf (the file itself is kept) and `Esc` hides it.

Where a workaround exists (for example, using Windows' own taskbar or Alt + Tab alongside Nimbus), we will list it in the related issue. We plan to track each limitation as an issue labeled `accessibility`.

## Feedback and improvements

If you have ideas for making Nimbus more accessible, or suggestions for improving this document, open an issue or start a discussion. Pull requests that fix accessibility problems, add accessible names, or improve this document are very welcome.

If you are running into a barrier right now, please use [Reporting accessibility issues](#reporting-accessibility-issues) above so it gets triaged properly.
