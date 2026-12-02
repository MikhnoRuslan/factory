# .NET and C#

- **SQL**: `FromSqlRaw`, `ExecuteSqlRaw`, `SqlCommand` or Dapper with interpolated or concatenated strings.
  `FromSql` and `FromSqlInterpolated` with an interpolated string are parameterized; `FromSqlRaw($"...")` is not.
- **Authorization**: controllers and minimal API endpoints without `[Authorize]` or `.RequireAuthorization()` when the
  project protects its others; `[AllowAnonymous]` added; resource ids from the route used without an ownership check.
- **Model binding**: entities bound directly from requests (over-posting of `IsAdmin`, `OwnerId`); missing validation
  where sibling endpoints validate.
- **Deserialization**: `BinaryFormatter`, `NetDataContractSerializer`, `LosFormatter`, Json.NET with `TypeNameHandling`
  other than `None`, `XmlSerializer` on types named by input.
- **Paths and processes**: `Path.Combine` with input (an absolute second argument replaces the first),
  `Process.Start` with input in the file name or arguments.
- **Crypto and random**: `System.Random` for tokens or ids that must be unguessable (use `RandomNumberGenerator`),
  `MD5`/`SHA1` for passwords, `ServerCertificateCustomValidationCallback` returning `true`.
- **Secrets**: values in `appsettings*.json` that look real, connection strings with passwords, secrets in log
  messages or exception text.
- **Web**: `Html.Raw` with input, CORS with `AllowAnyOrigin` and credentials, anti-forgery validation removed on
  cookie-authenticated forms, `Redirect(returnUrl)` without `Url.IsLocalUrl`.
