"""Browser smoke test for the local, synthetic AccessBroker sample. Run after a Release build."""
import asyncio
import os
from pathlib import Path
import secrets

from playwright.async_api import async_playwright, expect


async def verify():
    root = Path(__file__).resolve().parents[1]
    broker = root / 'samples/AccessBroker/bin/Release/net10.0/AccessBroker.dll'
    operator = secrets.token_hex(32)
    agent = secrets.token_hex(32)
    url = 'https://localhost:7457'
    process = await asyncio.create_subprocess_exec(
        'dotnet', str(broker), cwd=broker.parent, stdout=asyncio.subprocess.PIPE,
        env={**os.environ, 'MOFTA7_AGENT_PASSWORD': agent, 'MOFTA7_OPERATOR_PASSWORD': operator})
    try:
        async with asyncio.timeout(30):
            async for line in process.stdout:
                if b'Now listening on:' in line:
                    break
            else:
                raise RuntimeError('Broker did not start; check the HTTPS development certificate and port 7457.')
        async with async_playwright() as pw:
            client = await pw.request.new_context(base_url=url, ignore_https_errors=True,
                http_credentials={'username': 'agent', 'password': agent, 'send': 'always'},
                extra_http_headers={'X-Mofta7-Client': '1'})
            assert (await client.get('/mofta7/api')).status == 403
            browser = await pw.chromium.launch()
            page = await browser.new_page(ignore_https_errors=True,
                http_credentials={'username': 'operator', 'password': operator, 'origin': url})
            errors = []
            page.on('pageerror', lambda error: errors.append(str(error)))
            page.set_default_timeout(12000)
            await page.goto(url + '/mofta7/')
            await expect(page.get_by_text('No requests waiting for you.')).to_be_visible()
            task = asyncio.create_task(client.post('/agent/profile'))
            await page.get_by_role('button', name='Sign in', exact=True).click()
            await page.get_by_role('button', name='Remember this session').click()
            response = await task
            assert response.status == 200 and await response.json() == {'displayName': 'Sam Example'}
            await page.get_by_role('button', name='Saved rules').click()
            await page.get_by_role('button', name='Revoke').click()
            await expect(page.get_by_text('No active rules.')).to_be_visible()
            await page.get_by_role('button', name='Pending', exact=False).click()
            task = asyncio.create_task(client.post('/agent/profile'))
            await page.get_by_role('button', name='Deny').click()
            assert (await task).status == 403
            page.once('dialog', lambda dialog: dialog.accept())
            await page.get_by_role('button', name='Enable auto-approve').click()
            await page.get_by_role('button', name='Switch off').wait_for()
            assert (await client.post('/agent/profile')).status == 200
            await page.get_by_role('button', name='Activity').click()
            await page.get_by_text('ApprovalModeChanged', exact=True).first.wait_for()
            assert not errors, errors
            await client.dispose()
            await browser.close()
            print('PASS: separate operator and agent roles, sign-in, remember, revoke, deny, automatic review and history')
    finally:
        if process.returncode is None:
            process.terminate()
        await process.wait()


asyncio.run(verify())
