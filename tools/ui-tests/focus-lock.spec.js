const { test, expect } = require('@playwright/test');

async function openFocusWidget(page) {
  await page.addInitScript(() => {
    const config = JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, rules: [], shortcuts: [],
      pages: [{
        id: 'work', title: 'Work', enabled: true,
        widgets: [{
          id: 'fl-1', type: 'focus-lock', x: 0, y: 0, w: 4, h: 3,
          options: { defaultMinutes: 25, presets: ['15', '25', '45', '60'], blockTaskbar: true },
        }],
      }],
    });
    localStorage.setItem('cfg', config);
    localStorage.setItem('pb-demo-config', config);
  });
  await page.goto('/panel/');
  const widget = page.locator('.w-focus-lock');
  await expect(widget).toBeVisible();
  return widget;
}

test('triggers force focus mode, asks for minutes, locks visible windows, and turns off cleanly', async ({ page }) => {
  const widget = await openFocusWidget(page);
  await widget.getByRole('button', { name: 'Force focus mode' }).click();

  await expect(widget.locator('.fl-prompt')).toBeVisible();
  await widget.locator('.fl-min-inp').fill('30');
  await expect(widget.locator('.fl-win-row')).toHaveCount(3);
  await widget.locator('.fl-start').click();

  await expect(widget.locator('.fl-active')).toBeVisible();
  await expect(widget.locator('.fl-pill')).toHaveText('Locked');
  await expect(widget.locator('.fl-chip')).toHaveCount(2);

  await widget.getByRole('button', { name: 'Turn off focus mode' }).click();
  await expect(widget.locator('.fl-idle')).toBeVisible();
  await expect(widget.locator('.fl-pill')).toHaveText('Off');
});
