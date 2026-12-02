# Python

- **Injection**: `cursor.execute` with f-strings or `%`/`+` formatting instead of parameters; `subprocess` with
  `shell=True` and input; `os.system`; `eval`/`exec` on input.
- **Deserialization**: `pickle`, `marshal`, `shelve` on untrusted data; `yaml.load` without `SafeLoader`.
- **Web frameworks**: Django `mark_safe`/`|safe` and `extra()`/`raw()` with input, `csrf_exempt` added, `DEBUG = True`;
  Flask `render_template_string` with input, `send_file` with names from requests; FastAPI endpoints without the
  project's auth dependency.
- **Requests**: `verify=False`; URLs from input fetched on the server (SSRF).
- **Files**: `tarfile.extractall`/`zipfile.extractall` without checking member paths; `tempfile.mktemp`.
- **Random**: `random` for tokens (use `secrets`).
