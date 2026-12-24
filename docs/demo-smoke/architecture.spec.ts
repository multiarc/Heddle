import { expect, test } from '@playwright/test';

test('the architecture page renders the Mermaid lexer diagram', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));

  await page.goto('./');
  await page.locator('.VPSidebar').getByRole('link', { name: 'Architecture' }).click();
  const diagram = page.locator('.mermaid svg');
  await expect(diagram).toBeVisible();
  await expect(diagram).toContainText('DEFAULT');
  await expect(diagram).toContainText('CALL_RETURNED');
  await expect(diagram).toContainText('matching )');

  const style = diagram.locator('style');
  const light = await style.innerHTML();
  await page.locator('.VPNavBarAppearance button').click();
  await expect.poll(() => style.innerHTML()).not.toBe(light);
  await expect(diagram).toContainText('CALL_RETURNED');

  await page.reload();
  await expect(diagram).toContainText('CALL_RETURNED');
  expect(errors).toEqual([]);
});
