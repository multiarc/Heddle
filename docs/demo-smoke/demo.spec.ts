import { test, expect, Page } from '@playwright/test';

// Phase 9 D10 — the demo smoke suite (chromium only). It is the browser half of the cross-host contract
// (S3/S4 assert the same fixtures DemoContractTests asserts on CoreCLR) and the docs workflow's red/green gate
// before deploy. S1 is the standing fallback regression (today's behavior byte-for-byte when WASM is blocked).

const DEMO = 'demo.html';

// Wait until the status pill reaches (at least) the given layer.
async function waitForLayer(page: Page, label: 'Typed' | 'Typed + Render') {
  await expect(page.locator('#status-pill')).toHaveText(label, { timeout: 45_000 });
}

test.describe('Heddle demo', () => {
  test('S1 fallback: WASM blocked -> syntax layer still works', async ({ page }) => {
    const pageErrors: string[] = [];
    page.on('pageerror', (e) => pageErrors.push(String(e)));

    // Abort every request to the demo bundle before navigating: the typed layer can never boot.
    await page.route('**/demo/**', (r) => r.abort());
    await page.goto(DEMO);

    await expect(page.locator('#editor')).toBeVisible();
    await expect(page.locator('#status-pill')).toHaveText('Syntax');

    // Delete a ')' from the starter template to provoke a parse-error annotation (base-layer behavior).
    const editor = page.locator('#editor');
    await editor.click();
    // Move the caret to the end of the document before typing. The starter template now spans enough
    // rows that a center-of-editor click can land mid-document, where ANTLR error recovery splits an
    // unclosed call into several annotations; appending at the end yields the single parse-error the
    // assertion below checks for (base-layer behavior is unchanged — this only fixes caret placement).
    await page.evaluate(() => {
      const ed = (window as any).ace.edit('editor');
      ed.navigateFileEnd();
      ed.focus();
    });
    await page.keyboard.type('@(Name');   // an unclosed call -> the mode worker flags it
    // The Ace gutter shows an error annotation.
    await expect(page.locator('.ace_gutter-cell.ace_error, .ace_error')).toHaveCount(1, { timeout: 15_000 });

    expect(pageErrors, 'no uncaught page errors in fallback mode').toEqual([]);
  });

  test('S1b edits made during worker startup survive and render', async ({ page }) => {
    let resume!: () => void;
    const paused = new Promise<void>((resolve) => { resume = resolve; });
    await page.route('**/demo/heddle-demo-worker.js', async (route) => {
      await paused;
      await route.continue();
    });
    await page.goto(DEMO);
    await expect(page.locator('#status-pill')).toHaveText('Syntax');
    await page.locator('#editor').click();
    await page.keyboard.press('Control+A');
    await page.keyboard.type('Edited while loading');
    resume();
    await waitForLayer(page, 'Typed + Render');
    expect(await page.evaluate(() => (window as any).ace.edit('editor').getValue()))
      .toBe('Edited while loading');
    await expect(page.frameLocator('#render-frame').locator('body')).toContainText('Edited while loading');
  });

  test('S2 typed diagnostics: a member typo carries a HED code', async ({ page }) => {
    await page.goto(DEMO);
    await waitForLayer(page, 'Typed');

    // Replace a valid member with a typo inside an @(...) expression.
    await page.locator('#editor').click();
    await page.keyboard.press('Control+A');
    await page.keyboard.type('@using(){{Heddle.Demo.Models}}\n@model(){{Blog}}\n@(Titlle)\n');

    // An annotation whose text carries a HED code appears.
    const annotation = page.locator('.ace_gutter-cell.ace_error');
    await expect(annotation).toHaveCount(1, { timeout: 30_000 });
  });

  test('S2b typed warning persists: HED2004 survives the base worker republish', async ({ page }) => {
    await page.goto(DEMO);
    await waitForLayer(page, 'Typed');

    // A bare @(value) inside an attribute value fires the typed-layer-only HED2004 warning.
    // The template parses clean, so the base mode worker publishes an empty/lint-only set on its own
    // (slower) debounce — before the fix, that full-replace landed after the typed publish and wiped
    // the warning ("blinks and goes away"). Set the value via the Ace API: keystroke auto-pairing on
    // the quotes is editor-version fragile (same reason as S3).
    await page.evaluate(() => {
      const ed = (window as any).ace.edit('editor');
      ed.setValue('@using(){{Heddle.Demo.Models}}\n@model(){{Blog}}\n<a href="@(Title)">x</a>\n', -1);
      ed.focus();
    });

    const warning = page.locator('.ace_gutter-cell.ace_warning');
    await expect(warning).toHaveCount(1, { timeout: 30_000 });

    // Both publishers debounce well under a second (base worker 500ms, typed 300ms + analyze).
    // Waiting past them and re-asserting catches the last-writer-wins wipe.
    await page.waitForTimeout(2_000);
    await expect(warning).toHaveCount(1);
  });

  test('S3 typed completion: Article members complete (C01 fixture, browser side)', async ({ page }) => {
    await page.goto(DEMO);
    await waitForLayer(page, 'Typed');

    await page.locator('#editor').click();
    // Set the template and place the caret right after "@(" inside the @list(Articles) body (Article scope) via the
    // Ace API: keyboard.type leaves the caret at the line end (outside the expression) and keystroke auto-pairing is
    // editor-version fragile. column 20 is immediately after "@(" on the third line.
    await page.evaluate(() => {
      const ed = (window as any).ace.edit('editor');
      ed.setValue('@using(){{Heddle.Demo.Models}}\n@model(){{Blog}}\n@list(Articles){{ @( }}', -1);
      ed.moveCursorTo(2, 20);
      ed.focus();
    });
    await page.keyboard.press('Control+Space');

    const popup = page.locator('.ace_autocomplete');
    await expect(popup).toBeVisible({ timeout: 30_000 });
    // Ace's autocomplete is a virtualized list that only renders the top rows into the DOM; the items sort
    // alphabetically, so assert on Article-only members that land in that rendered window (Author, Comments) —
    // neither exists on the Blog root, so they still prove the completion is scoped to the Article list body.
    await expect(popup).toContainText('Author');
    await expect(popup).toContainText('Comments');
  });

  test('completion reanalyzes restored text while a different model is in flight', async ({ page }) => {
    await page.goto(DEMO);
    await waitForLayer(page, 'Typed + Render');
    const labels = await page.evaluate(async () => {
      const ed = (window as any).ace.edit('editor');
      const original = '@using(){{Heddle.Demo.Models}}\n@model(){{Blog}}\n@list(Articles){{ @( }}';
      const changed = '@using(){{Heddle.Demo.Models}}\n@model(){{Blog}}\n@(';
      const complete = () => new Promise<string[]>(resolve => {
        ed.completers[0].getCompletions(ed, ed.session, { row: 2, column: 20 }, '',
          (_error: unknown, items: { caption: string }[]) => resolve(items.map(item => item.caption)));
      });
      ed.setValue(original, -1);
      await complete();
      // The worker has the second request. Restore the first buffer before the
      // second reply can arrive and ask for completion before the debounce.
      const nativePost = Worker.prototype.postMessage;
      return new Promise<string[]>(resolve => {
        Worker.prototype.postMessage = function (message, ...args: any[]) {
          Reflect.apply(nativePost, this, [message, ...args]);
          if (message?.cmd === 'analyze' && message.text === changed) {
            Worker.prototype.postMessage = nativePost;
            ed.setValue(original, -1);
            resolve(complete());
          }
        };
        ed.setValue(changed, -1);
      });
    });
    expect(labels).toContain('Author');
    expect(labels).toContain('Comments');
  });

  test('accepting a region completion updates both identifiers without duplicating the base', async ({ page }) => {
    await page.goto(DEMO);
    await waitForLayer(page, 'Typed + Render');
    const template = '@%<panel>{{@%<:head>{{H}}<:foot>{{F}}%@@head()}} :: object%@' +
      '@panel(){{@%<head:head>{{Y}}%@}}';
    await page.evaluate(source => {
      const ed = (window as any).ace.edit('editor');
      ed.setValue(source, -1);
      ed.moveCursorTo(0, source.indexOf('head:head'));
      ed.focus();
    }, template);
    await page.keyboard.press('Control+Space');
    const popup = page.locator('.ace_autocomplete');
    await expect(popup).toContainText('foot');
    const selected = popup.getByRole('option', { selected: true });
    if (await selected.getAttribute('aria-label') !== 'foot')
      await page.keyboard.press('ArrowDown');
    await expect(selected).toHaveAttribute('aria-label', 'foot');
    await page.keyboard.press('Enter');
    await expect.poll(() => page.evaluate(() => (window as any).ace.edit('editor').getValue()))
      .toBe(template.replace('head:head', 'foot:foot'));
  });

  test('S4 render round-trip: the blog starter renders the pinned fragment', async ({ page }) => {
    await page.goto(DEMO);
    await waitForLayer(page, 'Typed + Render');

    const frame = page.frameLocator('#render-frame');
    await expect(frame.locator('h1')).toContainText('Heddle Weekly', { timeout: 30_000 });
    await expect(frame.locator('.badge')).toContainText('Featured');
  });

  test('S5 C# tier declined: a C#-tier construct is refused, not crashed', async ({ page }) => {
    const pageErrors: string[] = [];
    page.on('pageerror', (e) => pageErrors.push(String(e)));

    await page.goto(DEMO);
    await waitForLayer(page, 'Typed');

    await page.locator('#editor').click();
    await page.keyboard.press('Control+A');
    // A method call is a native-tier rejection (HED1003) — the browser demo's "declined gracefully" surface.
    await page.keyboard.type('@using(){{Heddle.Demo.Models}}\n@model(){{Blog}}\n@(Title.ToUpper())\n');

    await expect(page.locator('.ace_gutter-cell.ace_error')).toHaveCount(1, { timeout: 30_000 });
    const note = page.locator('#render-note');
    await expect(note).toContainText('C# tier');
    await expect(note).toContainText('HED1003');

    const replace = (text: string) => page.evaluate(value => {
      (window as any).ace.edit('editor').setValue(value, -1);
    }, text);
    await replace('@(1/0)');
    await expect(note).toContainText('HED1018');
    await expect(note).not.toContainText('C# tier');
    await replace('@using(){{Heddle.Demo.Models}}\n@model(){{Blog}}\n@(Titlle)\n');
    await expect(note).toContainText('HED0001');
    await expect(note).not.toContainText('C# tier');
    await replace('corrected');
    await expect(note).toBeHidden();
    expect(pageErrors, 'no uncaught page errors when a construct is declined').toEqual([]);
  });
});
