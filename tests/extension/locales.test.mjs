import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';

const messages = (lang) => JSON.parse(readFileSync(new URL(`../../extension/_locales/${lang}/messages.json`, import.meta.url), 'utf8'));

// C4: the popup section is not "Rules" (that word names the rules of the Baton app, 1.4.1): it says what it decides.
test('the popup section that decides what to intercept says so, not "Rules"', () => {
  assert.equal(messages('en').rulesTitle.message, 'When to intercept');
  assert.equal(messages('it').rulesTitle.message, 'Quando intercettare');
});

// The site menu's neutral choice points at the section by its (C4) name, so the two cannot drift apart.
test('the neutral choice of the site menu names the "When to intercept" section', () => {
  for (const lang of ['en', 'it']) {
    assert.ok(messages(lang).siteRuleNormal.message.includes(messages(lang).rulesTitle.message), lang);
  }
});

// The languages shipped are whatever tools/make_locales.py wrote from locales/extension (the complete ones). English is the
// language every other one falls back to for a missing message, so it must hold every key and be the manifest's default.
const shipped = readdirSync(new URL('../../extension/_locales/', import.meta.url), { withFileTypes: true })
  .filter((entry) => entry.isDirectory()).map((entry) => entry.name).sort();

test('English is the default locale and the source of the keys', () => {
  const manifest = JSON.parse(readFileSync(new URL('../../extension/manifest.json', import.meta.url), 'utf8'));
  assert.equal(manifest.default_locale, 'en');
  assert.ok(shipped.includes('en') && shipped.includes('it'));
});

test('no language has a key that English does not have, and Italian has them all', () => {
  const english = Object.keys(messages('en')).sort();
  for (const lang of shipped) {
    const keys = Object.keys(messages(lang));
    assert.deepEqual(keys.filter((key) => !english.includes(key)), [], lang);
    assert.ok(keys.every((key) => messages(lang)[key].message.trim() !== ''), `${lang}: a blank message`);
  }
  assert.deepEqual(Object.keys(messages('it')).sort(), english);
});
