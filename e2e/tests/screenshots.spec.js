// Six screenshots of the app on a phone, one per page, against the mock
// backend in ../mock. They are what the README shows, so they are checked in
// and this spec is how they are regenerated: `./e2e/run.sh`.
//
// Each page is waited on by something only the synced fixtures can put there,
// so a screenshot is never taken of a half-filled screen.

import { test, expect } from '@playwright/test';
import { featuredRecipeId } from '../mock/fixtures.js';

const shot = (page, name) => page.screenshot({ path: `screenshots/${name}.png` });

/// The app opens on a "waiting for your pantry" screen until the first sync
/// lands. Getting past it means the stream worked; everything else follows.
const synced = async (page) => {
  await expect(page.getByRole('link', { name: 'Focaccia' }).first()).toBeVisible({ timeout: 30_000 });
};

test.beforeEach(async ({ page }) => {
  // A failing mock shows up as an empty page and a useless timeout otherwise.
  page.on('pageerror', (err) => console.error('[page error]', err.message));
});

test('recipes', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await expect(page.getByRole('link', { name: 'Weeknight Beef Chili' })).toBeVisible();
  await shot(page, 'recipes');
});

test('recipe detail, Cooklang tab', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto(`/recipe/${featuredRecipeId}`);

  await page.getByRole('tab', { name: 'Cooklang' }).click();
  // CodeMirror mounts the text a tick after the tab switches.
  await expect(page.locator('.cm-content')).toContainText('@bread flour{500%g}');
  await shot(page, 'recipe-cooklang');
});

test('groceries', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/groceries');

  await expect(page.getByText('700 g baby potatoes')).toBeVisible();
  await shot(page, 'groceries');
});

test('shopping list', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/shopping-list');

  await expect(page.getByText('Total $199.49')).toBeVisible();
  await shot(page, 'shopping-list');
});

// Not a screenshot: the shopping list end to end, as far as a backend that
// opens no links can take it.
test('shopping list: add, edit, cross off, remove, archive', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/shopping-list');
  await expect(page.getByText('Total $199.49')).toBeVisible();

  const blank = page.getByLabel('Paste an Amazon or product link');
  await blank.fill('two mugs');
  await blank.press('Enter');
  await expect(page.getByText("That isn't a link")).toBeVisible();
  await blank.fill('Two Mugs https://mugs.test/two?ref=share');
  await blank.press('Enter');
  await expect(blank).toHaveValue('');

  const mugs = page.getByRole('listitem').filter({ hasText: 'mugs.test' });
  await expect(mugs.getByRole('link')).toHaveAttribute('href', 'https://mugs.test/two?ref=share');
  await expect(mugs).toContainText('looking it up');
  await expect(page.getByText('2 without a price')).toBeVisible();

  await page.getByRole('button', { name: 'Edit mugs.test/two' }).click();
  await page.getByLabel('Name', { exact: true }).fill('Two mugs');
  await page.getByLabel('Price', { exact: true }).fill('$1,030');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText('Total $1,229.49')).toBeVisible();

  await page.getByLabel('Cross off Two mugs').check();
  await expect(page.getByText('$174.99 not crossed off')).toBeVisible();

  await mugs.getByTitle('Remove from the list').click();
  await page.getByRole('button', { name: 'Remove', exact: true }).click();
  await expect(page.getByText('Total $199.49')).toBeVisible();

  await page.getByRole('button', { name: 'Archive' }).click();
  await page.getByRole('button', { name: 'Archive' }).last().click();
  await expect(page.getByText('Nothing on the list yet')).toBeVisible();

  // The groceries are another list, and still there.
  await page.goto('/groceries');
  await expect(page.getByText('700 g baby potatoes')).toBeVisible();
});

test('menu', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/menu');

  await expect(page.getByRole('link', { name: 'Sheet-pan Chicken Thighs' })).toBeVisible();
  await shot(page, 'menu');
});

test('settings', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/settings');

  await expect(page.getByText('Dana Whitfield')).toBeVisible();
  // The QR code arrives a tick after the page: it is drawn to a data URL and
  // then set as the image's src, so until it lands the box says "Drawing…".
  await expect(page.getByRole('img', { name: /QR code for pantry/ })).toBeVisible();
  await shot(page, 'settings');
});
