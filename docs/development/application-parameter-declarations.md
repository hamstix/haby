# Application parameter declaration support

The current manifest import supports the four scalar definitions and the
`object` definition. Object values can contain nested JSON arrays, objects and
null. A root parameter value must match its definition. A Component can declare
literal `parameterDefaults` for Application parameter keys. JSON documents can
declare `parameterProjections` using `parameterRef` and a canonical, nonempty
JSON Pointer. Import rejects static collisions with the template and other
projections. Missing effective values and Profile-dependent conflicts belong
to planning once parameter execution is implemented.

Only string `defaultExpression` declarations can use substitutions. The two
supported placeholders are `{{ environment.key }}` and
`{{ application.id }}`. Literal strings and object members are stored as data,
including strings that resemble placeholders or names that resemble secret
references.

This slice imports, compares and stores declarations. Planning and execution
of parameterized manifests remain unsupported. Operator assignment and
configuration delivery will use their existing authorization boundaries.

No fresh catalog is required for this declaration slice. The normalized
snapshot retains its existing version and stores the new fields when present.
Existing revisions keep their accepted identity and snapshot. New imports
must pass the current expression and literal validation, including when a
previously accepted manifest is submitted again.
