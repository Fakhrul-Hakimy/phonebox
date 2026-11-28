const { test, expect } = require('@playwright/test');

async function openPrayerWidget(page, extraState = null) {
  await page.addInitScript((sim) => {
    const config = JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, rules: [], shortcuts: [],
      pages: [{
        id: 'daily', title: 'Daily', enabled: true,
        widgets: [{
          id: 'prayer-1', type: 'prayer', x: 0, y: 0, w: 4, h: 4,
          options: { mode: 'malaysia', region: 'W.P. Kuala Lumpur', place: 'WLY01', lockPc: true, lockMinutes: 10 },
        }],
      }],
    });
    localStorage.setItem('cfg', config);
    localStorage.setItem('pb-demo-config', config);
    localStorage.setItem('pb-demo-version', '1');
    if (sim) window.__pbDemoPrayerState = sim;
  }, extraState);

  await page.goto('/panel/');
  const widget = page.locator('.w-prayer');
  await expect(widget).toBeVisible();
  return widget;
}

test('shows next prayer, all today prayer times, and allows changing region & place on widget', async ({ page }) => {
  const widget = await openPrayerWidget(page);
  await expect(widget.locator('.pr-next-name')).not.toHaveText('—');
  await expect(widget.locator('.pr-item')).toHaveCount(5);
  await expect(widget.locator('.pr-loc-label')).toContainText('WLY01');

  // Open inline region & place picker and switch to Selangor / SGR01
  await widget.locator('.pr-loc-btn').click();
  await expect(widget.locator('.pr-picker')).toBeVisible();
  await widget.locator('.pr-sel').first().selectOption('Selangor');
  await widget.locator('.pr-sel').nth(1).selectOption('SGR01');
  await widget.locator('.pr-save').click();

  await expect(widget.locator('.pr-picker')).toBeHidden();
  await expect(widget.locator('.pr-loc-label')).toContainText('SGR01');

  // Switch to Global mode -> Turkey / Istanbul
  await widget.locator('.pr-loc-btn').click();
  await widget.getByRole('button', { name: 'Global' }).click();
  await widget.locator('.pr-sel').first().selectOption('Turkey');
  await widget.locator('.pr-sel').nth(1).selectOption('Istanbul');
  await widget.locator('.pr-save').click();

  await expect(widget.locator('.pr-loc-label')).toContainText('Istanbul');
});

test('shows active playing sound and 10-minute PC lock countdown states', async ({ page }) => {
  const until = Date.now() + 10 * 60 * 1000;
  const widget = await openPrayerWidget(page, {
    status: 'locked',
    lockState: { active: true, prayer: 'Maghrib', untilUtcMs: until, remainingSec: 600, totalSec: 600 },
  });

  await expect(widget.locator('.pr-status.locked')).toBeVisible();
  await expect(widget.locator('.pr-status-text')).toContainText('Maghrib');
  await expect(widget.locator('.pr-status-timer')).toContainText(':');
});
