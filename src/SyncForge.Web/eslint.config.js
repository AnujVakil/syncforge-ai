import eslint from '@eslint/js';
import typescript from 'typescript-eslint';
import globals from 'globals';

export default [
  { ignores: ['dist'] },
  eslint.configs.recommended,
  ...typescript.configs.recommended,
  { files: ['src/**/*.{ts,tsx}'], languageOptions: { globals: globals.browser } },
];
