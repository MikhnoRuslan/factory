# Java and Kotlin (JVM)

- **SQL**: `Statement.execute*` or JPA `createQuery`/`createNativeQuery` with concatenated input; `@Query` with SpEL
  on input.
- **Deserialization**: `ObjectInputStream.readObject` on untrusted data; Jackson default typing
  (`enableDefaultTyping`, `@JsonTypeInfo(use = Id.CLASS)`); XStream without an allow-list.
- **XML**: parsers that do not disable external entities (XXE): `DocumentBuilderFactory`, `SAXParserFactory`,
  `XMLInputFactory`.
- **Spring Security**: `permitAll()` widened, `csrf().disable()` for cookie sessions, methods without `@PreAuthorize`
  where siblings have it.
- **Processes and paths**: `Runtime.exec` with input; `new File(base, input)` without normalizing and checking.
- **Templates**: Thymeleaf `th:utext`, SpEL or OGNL evaluated on input.
