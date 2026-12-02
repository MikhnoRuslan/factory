# Web front end and Node.js (TypeScript, JavaScript)

- **XSS**: `dangerouslySetInnerHTML`, `innerHTML`, `outerHTML`, `document.write`, `v-html`, `[innerHTML]`,
  `bypassSecurityTrust*` with data that is not a constant; URLs from data in `href`/`src` without rejecting
  `javascript:`.
- **Secrets in the bundle**: API keys, tokens or internal URLs in front-end code or in `VITE_`, `NEXT_PUBLIC_`,
  `REACT_APP_` variables; everything in the bundle is public.
- **Tokens**: access tokens in `localStorage` where the project uses cookies; tokens in URLs or logs.
- **Authorization in the client only**: hiding a button is not a check; the API it calls must check too.
- **postMessage**: listeners without an origin check; `postMessage(..., '*')` with sensitive data.
- **Node.js**: `child_process.exec` with input (use `execFile` with an argument array), `eval`, `new Function` or `vm`
  with input, path traversal in `fs` calls with names from requests, prototype pollution through deep merges of
  request bodies, SSRF through `fetch` of URLs from input, `express.static` on a folder with sensitive files.
- **Dependencies**: new packages with install scripts, little-known names close to popular ones.
