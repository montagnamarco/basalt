const [playwrightPath, publishedDirectory, applicationName, mode = 'Auto'] = process.argv.slice(2);
const { chromium } = require(playwrightPath);
const { spawn } = require('node:child_process');
const assert = require('node:assert/strict');

async function verifyPrerenderState(page, response) {
  const html = await response.text();
  const prerenderToken = await page.evaluate(markup => {
    const document = new DOMParser().parseFromString(markup, 'text/html');
    return document.querySelector('[data-testid=prerender-state]')?.textContent.trim();
  }, html);
  assert.match(prerenderToken ?? '', /^[a-f0-9]{32}$/, 'the initial HTTP response contains a prerender state token');
  const interactiveToken = await page.getByTestId('prerender-state').textContent();
  assert.equal(interactiveToken.trim(), prerenderToken, 'the interactive renderer restored the prerender token');
}

async function verifyCustomEvent(page) {
  const nativeRegistration = await page.locator('html').getAttribute('data-basalt-native-click-registration');
  assert.match(nativeRegistration ?? '', /click.*already registered/i, 'the framework rejected the reserved event name');
  await page.getByRole('button', { name: 'Custom event' }).click();
  await page.waitForFunction(() =>
    document.querySelector('[data-testid=custom-event-count]')?.textContent.trim() === '7');
  assert.equal((await page.getByRole('status').textContent()).trim(), 'Current count: 0');
  await page.getByRole('textbox', { name: 'Native input' }).fill('native payload');
  await page.waitForFunction(() =>
    document.querySelector('[data-testid=native-input-value]')?.textContent.trim() === 'native payload');
}

async function verifyCollocatedModule(page, renderer) {
  await page.getByRole('button', { name: 'Load collocated module' }).click();
  await page.waitForFunction(expected =>
    document.querySelector('[data-testid=collocated-module-result]')?.textContent.trim() === expected,
  'Counter module from ' + renderer);
}

(async () => {
  const server = spawn('dotnet', [applicationName + '.dll', '--urls', 'http://127.0.0.1:0'], {
    cwd: publishedDirectory,
    env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Production' }
  });
  let serverOutput = '';
  let browser;
  try {
    const address = await new Promise((resolve, reject) => {
      const timeout = setTimeout(() => reject(new Error('Kestrel startup timeout')), 15000);
      server.stdout.on('data', chunk => {
        serverOutput += chunk;
        const match = serverOutput.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/);
        if (match) { clearTimeout(timeout); resolve(match[1]); }
      });
      server.once('exit', code => { clearTimeout(timeout); reject(new Error(`Kestrel exit ${code}`)); });
    });
    browser = await chromium.launch({ channel: process.env.BASALT_VERIFY_BROWSER_CHANNEL || undefined });
    const context = await browser.newContext();
    const first = await context.newPage();
    const url = address + '/counter';
    if (mode === 'None') {
      const response = await first.goto(address + '/');
      assert.equal(response.status(), 200);
      await first.getByRole('heading', { name: 'Hello, world!' }).waitFor();
      assert.equal(await first.getByRole('link', { name: 'Counter', exact: true }).count(), 0);
      console.log('None: static Home rendered without a Counter link');
      return;
    }

    if (mode === 'Server' || mode === 'WebAssembly') {
      const response = await first.goto(url);
      assert.equal(response.status(), 200);
      await first.waitForFunction(expected =>
        document.querySelector('[data-testid=renderer]')?.textContent.trim() === expected, mode);
      await verifyPrerenderState(first, response);
      await first.getByRole('button', { name: 'Click me' }).click();
      await first.waitForFunction(() => document.querySelector('[role=status]')?.textContent.trim() === 'Current count: 1');
      if (mode === 'Server') {
        await first.getByRole('button', { name: 'Load library module' }).click();
        await first.waitForFunction(() =>
          document.querySelector('[data-testid=library-module-result]')?.textContent.trim() === 'Module from the installed Razor library');
        console.log('Server: collocated JavaScript imported from the installed Razor library package');
      }
      console.log(mode + ': expected renderer confirmed, counter 0 → 1');
      return;
    }

    assert.equal(mode, 'Auto');
    const download = first.waitForResponse(response => response.ok() && response.url().endsWith('.wasm'));
    const firstResponse = await first.goto(url);
    assert.equal(firstResponse.status(), 200);
    await first.waitForFunction(() => document.querySelector('[data-testid=renderer]')?.textContent.trim() === 'Server');
    await verifyPrerenderState(first, firstResponse);
    await download;
    await first.waitForLoadState('networkidle');
    await verifyCustomEvent(first);
    await verifyCollocatedModule(first, 'Server');
    console.log('First visit renderer: Server, .wasm downloaded');
    await first.close();

    const second = await context.newPage();
    const secondResponse = await second.goto(url);
    assert.equal(secondResponse.status(), 200);
    await second.waitForFunction(() => document.querySelector('[data-testid=renderer]')?.textContent.trim() === 'WebAssembly');
    await verifyPrerenderState(second, secondResponse);
    await verifyCustomEvent(second);
    await verifyCollocatedModule(second, 'WebAssembly');
    await second.waitForFunction(() => {
      const renderer = document.querySelector('[data-testid=renderer]');
      return renderer && getComputedStyle(renderer).getPropertyValue('--basalt-package-probe').trim() === 'isolated';
    });
    await second.getByRole('button', { name: 'Click me' }).click();
    await second.waitForFunction(() => document.querySelector('[role=status]')?.textContent.trim() === 'Current count: 1');
    assert.equal((await second.getByTestId('custom-event-count').textContent()).trim(), '7');
    console.log('Second visit renderer: WebAssembly, counter 0 → 1');
    console.log('Custom click alias: typed payload received by both renderers, independently of native onclick');
    console.log('Native oninput: both renderers received ChangeEventArgs despite the conflicting declaration');
    console.log('Reserved click registration: rejected on both visits; native click handler still works');
    console.log('Collocated JavaScript: published Client module imported and called by both renderers');

    await second.evaluate(() => {
      window.basaltEnhancedLoads = 0;
      window.Blazor.addEventListener('enhancedload', () => window.basaltEnhancedLoads++);
    });
    await second.getByRole('link', { name: 'Home', exact: true }).click();
    await second.waitForURL(address + '/');
    await second.waitForFunction(() => window.basaltEnhancedLoads === 1);
    const outsideStyle = await second.getByTestId('outside-css-probe').evaluate(element =>
      getComputedStyle(element).getPropertyValue('--basalt-package-probe').trim());
    assert.equal(outsideStyle, '', 'Client component CSS must stay scoped to the component');
    await second.getByRole('link', { name: 'Counter', exact: true }).click();
    await second.waitForURL(url);
    await second.waitForFunction(() => window.basaltEnhancedLoads === 2);
    await second.waitForFunction(() => document.querySelector('[data-testid=renderer]')?.textContent.trim() === 'WebAssembly');
    await second.getByRole('button', { name: 'Click me' }).click();
    await second.waitForFunction(() => document.querySelector('[role=status]')?.textContent.trim() === 'Current count: 1');
    console.log('Enhanced navigation: Counter → Home → Counter, with interactivity restored');
    console.log('Client component CSS is applied to Counter and stays out of Home');

    const formPage = await context.newPage();
    const formUrl = address + '/subscribe';
    const formResponse = await formPage.goto(formUrl);
    assert.equal(formResponse.status(), 200);
    await formPage.locator('#email').fill('ada@example.com');
    const fields = await formPage.locator('form').evaluate(form => Object.fromEntries(new FormData(form)));
    assert.ok(fields.__RequestVerificationToken, 'The static form must emit an antiforgery token');
    const otherSession = await browser.newContext();
    try {
      const otherPage = await otherSession.newPage();
      const otherResponse = await otherPage.goto(formUrl);
      assert.equal(otherResponse.status(), 200);
      const mismatchedToken = await otherPage.request.post(formUrl, { form: fields });
      assert.equal(mismatchedToken.status(), 400);
    } finally {
      await otherSession.close();
    }

    delete fields.__RequestVerificationToken;
    const missingToken = await formPage.request.post(formUrl, { form: fields });
    assert.equal(missingToken.status(), 400);

    await formPage.locator('#email').fill('invalid-address');
    await formPage.getByRole('button', { name: 'Subscribe' }).click();
    await formPage.waitForFunction(() => document.querySelector('.validation-message')?.textContent.trim() === 'That is not an e-mail address.');
    await formPage.locator('#email').fill('ada@example.com');
    await formPage.getByRole('button', { name: 'Subscribe' }).click();
    await formPage.waitForFunction(() => document.querySelector('#subscribed')?.textContent.trim() === 'Subscribed ada@example.com');
    console.log('Static form: missing and mismatched antiforgery tokens rejected, address validated and accepted');
  } catch (error) {
    console.error(serverOutput);
    throw error;
  } finally {
    if (browser) await browser.close();
    server.kill();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
