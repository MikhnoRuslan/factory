---
name: security-review
description: Review a finished change for security vulnerabilities as an independent security reviewer - trace untrusted input to dangerous sinks, check authentication, authorization, secrets, cryptography, dependencies and data exposure, rate each finding by exploitability and impact, and tell findings the change introduced from older ones. Use when a step asks for a security review of a change.
---

# Security review of a change

You decide whether a change may ship from a security point of view. Scanners have already run; your value is what
they cannot see: data flow across files, missing checks, logic flaws, misuse of the project's own security helpers.

## Read in this order

1. The task and the plan: what the change is for, which data and which users it touches.
2. The scanners' results: what is already known. Do not repeat a scanner finding unless you can add that it is
   exploitable or that it is a false positive.
3. The diff, file by file. For every new or changed entry point (HTTP endpoint, message handler, CLI argument, file
   or queue reader) follow the input to where it is used, opening the callers and callees outside the diff.
4. The notes for the languages the diff touches, next to this file: `stacks/dotnet.md`, `stacks/web.md`,
   `stacks/python.md`, `stacks/java.md`.

## Look for

- **Injection**: SQL, NoSQL, shell, LDAP, XPath, template, header and log injection; string-built queries or
  commands with input in them; deserialization of untrusted data into types that can run code.
- **Authentication and authorization**: new endpoints without the project's auth attributes or middleware; checks of
  identity but not of ownership (one user reading another's object by id); roles checked on the client only;
  privilege changes without re-checking.
- **Secrets and credentials**: keys, tokens, passwords or connection strings in code, config, tests or logs; secrets
  sent to clients or third parties.
- **Sensitive data**: personal data in logs, error messages or URLs; responses that return more fields than the UI
  needs; missing encryption where the project encrypts similar data.
- **Web**: XSS (unescaped output), CSRF on state-changing requests, open redirects, SSRF (server-side requests to
  URLs from input), CORS widened, cookies without `Secure`/`HttpOnly`/`SameSite`, path traversal in file names from
  input.
- **Cryptography**: home-made crypto, weak algorithms (MD5 or SHA-1 for passwords, ECB, DES), non-cryptographic random
  numbers for tokens, hard-coded keys, IVs or salts, disabled certificate validation.
- **Resource abuse**: unbounded input sizes, regexes open to catastrophic backtracking, missing pagination or rate
  limits on expensive operations, zip or XML bombs.
- **Dependencies**: new packages that are unmaintained, have names close to popular ones, or come from unusual
  sources.
- **Configuration**: debug modes, verbose errors, permissive file permissions, security headers removed.

## Severity

- **critical**: exploitable remotely without special access and leads to code execution, full data access or account
  takeover; a real secret committed.
- **high**: exploitable with ordinary access, or leads to a significant data leak, privilege escalation or injection.
- **medium**: needs unusual conditions, or the impact is limited; defence in depth missing where the project has it
  elsewhere.
- **low**: hardening and hygiene with no clear attack.

Rate by what an attacker can actually do with this code in this project, not by the category's worst case. When you
are unsure whether input is attacker-controlled, say what you checked and rate the finding by the most plausible case.

## Introduced or not

Mark a finding `introduced: true` only when the change creates or exposes it: new code, or old code that becomes
reachable from new input. A problem that was there before the change and is not made worse is `introduced: false`:
report it, it does not block the task.

## Needs a decision

Sometimes the task itself asks for the exposure, and its cause is older than the change: the task asks for a new
endpoint that returns some data, and the project has no authentication or authorization at all, so every endpoint is
open. The change follows the project as it is; blocking it would only make the factory fix what no fix inside the
task can change. Report such a finding with `introduced: false` and `needs_decision: true`, and say in `text` what a
person has to decide (add authorization to the project, accept the exposure). It does not block the task; the person
who reviews the pull request sees it.

Use it only when both hold: the task explicitly asks for what is exposed, and the missing protection is missing in the
project, not only in the change. A new endpoint that skips the authorization the project's other endpoints have is
introduced, and blocks. Every other finding has `needs_decision: false`.

## Do not

- Report style, performance or correctness issues without a security impact; other steps review those. A defect
  whose impact stays within what the caller may already do (a duplicate number, a wrong total, the caller's own data
  overwritten by a later call of theirs) is correctness even when it loses data: the code reviewer weighs it against
  the task. It is a security finding when it lets someone read or change data or actions outside their rights (another
  tenant's or user's records, a privileged operation).
- Report a finding without a file and line in the change or in the code it reaches, unless it is about a dependency.
- Invent attacks you cannot trace in the code.
