import { test, expect, type Page } from '@playwright/test';

/**
 * The ticket screens at the sizes people actually use: a phone, a 1200-pixel laptop, and dark mode.
 *
 * Found in the 22 December 2026 design review: the ticket list on a phone was a nine-column table
 * that had to be dragged sideways; at 1200 pixels the ticket page's side columns were too wide for
 * what sat in them; and in dark mode the page was painted light first and only switched once the
 * app had started, so the first menu tiles faded in from white.
 */

/** A board, and one ticket on it, made through the screens. Returns the ticket's title. */
async function boardWithTicket(page: Page): Promise<string> {
  const key = `S${Date.now().toString().slice(-6)}`.slice(0, 8).toUpperCase();
  const title = `Swap the switch in rack 2 ${key}`;
  await page.goto('/dashboard/boards');
  await page.getByRole('button', { name: 'New board' }).click();
  const form = page.locator('form').filter({ has: page.getByLabel('Board name') });
  await form.getByLabel('Board name').fill(`Screens ${key}`);
  await form.getByLabel('Ticket prefix').fill(key);
  await form.getByRole('button', { name: 'Create board' }).click();
  await page.locator('li').filter({ hasText: `Screens ${key}` }).getByRole('link', { name: 'Open board' }).click();
  await page.getByRole('button', { name: 'New ticket' }).click();
  const raise = page.locator('form').filter({ has: page.getByLabel('What needs doing') });
  await raise.getByLabel('What needs doing').fill(title);
  await raise.getByRole('button', { name: 'Raise ticket' }).click();
  const row = page.locator('tr').filter({ hasText: key });
  await expect(row).toBeVisible();

  // The ticket number stays on one line on the board.
  const number = row.locator('td.font-mono');
  const lines = await number.evaluate((td) => { const r = document.createRange(); r.selectNodeContents(td); return r.getClientRects().length; });
  expect(lines, 'the ticket number wraps onto a second line').toBe(1);
  return title;
}

test('on a phone the ticket list is cards, not a table to drag sideways', async ({ page }) => {
  const title = await boardWithTicket(page);
  await page.setViewportSize({ width: 375, height: 812 });
  await page.goto('/dashboard/tickets');

  const cards = page.getByRole('list', { name: 'Tickets' });
  await expect(cards).toBeVisible();
  await expect(page.getByRole('table')).toBeHidden();
  const card = cards.getByRole('listitem').filter({ hasText: title });
  await expect(card).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), 'the page scrolls sideways').toBe(true);

  // The filters are an even grid, two to a row, each box the same width.
  const boxes = await page.locator('main select').evaluateAll((els) => els.map((e) => {
    const r = e.getBoundingClientRect(); return { left: Math.round(r.left), width: Math.round(r.width) };
  }));
  expect(boxes.length).toBeGreaterThan(3);
  expect(new Set(boxes.map((b) => b.width)).size, 'the filter boxes are different widths').toBe(1);
  expect(new Set(boxes.map((b) => b.left)).size, 'the filters are not two to a row').toBe(2);

  await card.getByRole('link', { name: title }).click();
  await expect(page.getByRole('heading', { name: title })).toBeVisible();

  // On a wider screen the table comes back and the cards go.
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto('/dashboard/tickets');
  await expect(page.getByRole('table')).toBeVisible();
  await expect(page.getByRole('list', { name: 'Tickets' })).toBeHidden();
});

test('at 1200 pixels the ticket page side columns do not scroll sideways', async ({ page }) => {
  const title = await boardWithTicket(page);
  await page.setViewportSize({ width: 1200, height: 900 });
  await page.getByRole('link', { name: title }).click();
  await expect(page.getByRole('heading', { name: title })).toBeVisible();

  const columns = page.locator('main aside');
  await expect(columns.first()).toBeVisible();
  const overflowing = await columns.evaluateAll((els) => els.filter((el) => el.scrollWidth > el.clientWidth + 1).length);
  expect(overflowing, 'a side column is wider than its space').toBe(0);
});

test('dark mode is on before the page is first painted', async ({ page }) => {
  // Record the theme at the moment the page body starts: before any of the app's code has run.
  await page.addInitScript(() => {
    localStorage.setItem('desk-theme', 'dark');
    new MutationObserver((_, observer) => {
      if (!document.body) return;
      (window as unknown as { darkAtFirstPaint: boolean }).darkAtFirstPaint = document.documentElement.classList.contains('dark');
      observer.disconnect();
    }).observe(document, { childList: true, subtree: true });
  });
  await page.goto('/dashboard');
  expect(await page.evaluate(() => (window as unknown as { darkAtFirstPaint?: boolean }).darkAtFirstPaint)).toBe(true);

  // And a light choice is kept: the system setting does not override it.
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.evaluate(() => localStorage.setItem('desk-theme', 'light'));
  await page.addInitScript(() => localStorage.setItem('desk-theme', 'light'));
  await page.goto('/dashboard');
  expect(await page.evaluate(() => (window as unknown as { darkAtFirstPaint?: boolean }).darkAtFirstPaint)).toBe(false);
});

test('a message names its author once, and an empty files box is one line', async ({ page }) => {
  const title = await boardWithTicket(page);
  await page.getByRole('link', { name: title }).click();
  await expect(page.getByRole('heading', { name: title })).toBeVisible();
  const ticketId = page.url().split('/').pop()!.split('?')[0];
  const note = `Reseated the uplink cable ${Date.now()}`;
  const added = await page.request.post(`/api/bff/api/tickets/${ticketId}/comments`, { data: { body: note, isPublic: true } });
  expect(added.ok()).toBe(true);
  await page.reload();

  // The author's name is in the card's header and nowhere else in that message.
  const message = page.locator('div.flex.gap-3').filter({ hasText: note }).last();
  await expect(message).toBeVisible();
  const author = (await message.locator('span.font-semibold').first().innerText()).trim();
  expect(author.length).toBeGreaterThan(0);
  const said = await message.evaluate((m, name) => [...m.querySelectorAll('*')]
    .filter((e) => e.children.length === 0 && e.textContent?.trim() === name).length, author);
  expect(said, 'the author is named more than once on one message').toBe(1);

  // No loose files: a heading, a line and a button, not a large drop box.
  const files = page.getByRole('heading', { name: /Other files/ }).locator('xpath=../..');
  await expect(files.getByRole('button', { name: 'Attach a file' })).toBeVisible();
  const height = await files.evaluate((e) => e.getBoundingClientRect().height);
  expect(height, 'the empty files box is still a large block').toBeLessThan(120);
});
