import { test,expect } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import path from 'node:path';
const accessible=async page=>{
  const {violations}=await new AxeBuilder({page}).withTags(['wcag2a','wcag2aa','wcag21a','wcag21aa']).analyze();
  expect(violations.map(v=>[v.id,v.nodes.map(n=>n.target)])).toEqual([]);
};
for(const width of [1320,375])test('review and confirmation '+width,async({page})=>{
  const button=name=>page.getByRole('button',{name,exact:true});
  const click=name=>button(name).click();
  const actor=async label=>{
    await page.locator('#actor').selectOption({label});
    await expect(page.locator('aside h2')).toHaveText(label);
  };
  const owners=async()=>{
    await actor('Owner A');
    await click('Simulate Owner Signature');
    await expect(button('Simulate Owner Signature')).toHaveCount(0);
    await actor('Owner B');
    await click('Simulate Owner Signature');
    await expect(button('Simulate Owner Signature')).toHaveCount(0);
  };
  await page.setViewportSize({width,height:860});
  await page.goto('/');
  await click('Start Preview');
  await click('Simulate Blocked Nonce');
  await click('Cancel Earlier Operation');
  for(const action of ['Deploy Token','Attach Access Registry','Allow Alice and Bob','Mint to Alice']){
    await click(action);
    await expect(page.locator('dl')).toBeVisible();
    await owners();
    await expect(button('View Receipt')).toHaveCount(0);
    await click('Check Confirmation');
    await expect(button('View Receipt')).toBeVisible();
    await actor('Administrator');
  }
  await actor('Alice');
  await page.locator('#amount').fill('1.234567');
  await click('Review Transfer to Bob');
  await expect(button('Simulate Holder Signature')).toBeVisible();
  await expect(page.getByText('Safe nonce',{exact:true})).toHaveCount(0);
  await click('Simulate Holder Signature');
  await click('Check Confirmation');
  await expect(page.locator('.balance')).toContainText('Bob · 1.234567 HBR');
  await accessible(page);
  expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
  const receipt=button('View Receipt');
  await receipt.focus();
  await page.keyboard.press('Enter');
  await expect(page.getByRole('dialog')).toBeVisible();
  await accessible(page);
  if(process.env.PREVIEW_SCREENSHOTS)
    await page.screenshot({path:path.resolve(process.env.PREVIEW_SCREENSHOTS+'-'+width+'.png'),fullPage:true});
  await page.keyboard.press('Escape');
  await expect(receipt).toBeFocused();
  await click('Sign Out');
  await expect(button('Start Preview')).toBeVisible();
});
test('browser contexts have separate sessions',async({page,browser})=>{
  await page.goto('/');
  await page.getByText('Start Preview').click();
  await expect(page.locator('#actor')).toBeVisible();
  const other=await browser.newPage({ignoreHTTPSErrors:true});
  try{
    await other.goto(page.url());
    await expect(other.getByText('Start Preview')).toBeEnabled();
  }finally{await other.close();}
});
