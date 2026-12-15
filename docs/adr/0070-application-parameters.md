# ADR-070: Application parameters and Component defaults

- Status: Accepted
- Date: 2026-12-13
- Delivery: Required before P4. See the [implementation and review cards](../development/application-parameters.md).

## Context

An Application developer owns the meaning and validation of a setting. An installation operator needs to override it without editing the manifest. Components can share a definition and use different defaults. Profiles continue to supply reusable installation configuration independently.

This decision supersedes the earlier parameter scope, scalar-only contract, Liquid and implicit template substitution rules in ADR-009, ADR-017, ADR-019 and ADR-020 for the current alpha. Preserve exact equality, immutable manifest identity and operator ownership. This is a target contract. Existing builds that only store declarations cannot execute it.

## Definitions and consumption

Use one definition per stable `spec.parameters` key. Keep `string`, `boolean`, `integer` and `number` with their existing constraints and exact numeric semantics. Add `object`. A parameter root cannot be null or an array. An object may be empty or contain ordinary JSON, including nested objects, arrays and null. Enforce the existing size, depth, duplicate-key and exact-number rules. The application validates its internal object shape. Do not introduce nested parameter schemas or interpret embedded data as commands, deferred nodes or secret references.

Use a literal `default` or a string-only `defaultExpression`, never both. The only substitutions are `{{ environment.key }}` and `{{ application.id }}` in text. Validate the closed syntax at import and resolve against the exact planning context. Reject other expressions. No Liquid, functions, parameter references or ambient inputs. Literal defaults, Component defaults and operator values are always data.

A Component may supply literal `parameterDefaults` for declared keys under the same type and constraints. A JSON document may contain `parameterProjections`. Each entry names a declared parameter and a nonempty canonical JSON Pointer relative to the document root. Insert the complete typed value with existing object-only composition rules. Create missing object parents, reject existing leaves, overlapping projections and traversal through arrays or scalars. Check static errors during import and resolved layout conflicts during planning. Project a value into any number of disjoint destinations.

Example fragment of `spec`:

```json
{
  "parameters": {
    "timeout": { "type": "integer", "minimum": 1, "maximum": 3600, "default": 30 },
    "prefix": { "type": "string", "defaultExpression": "{{ environment.key }}_" },
    "batch": { "type": "object", "default": { "Size": 100, "Enabled": true } }
  },
  "components": {
    "api": {
      "parameterDefaults": { "timeout": 10 },
      "documents": {
        "settings": {
          "format": "json", "fileName": "appsettings.json", "template": {},
          "parameterProjections": [
            { "parameterRef": "timeout", "path": "/Client/Timeout" },
            { "parameterRef": "prefix", "path": "/Prefix" },
            { "parameterRef": "batch", "path": "/Batch" }
          ]
        }
      }
    },
    "worker": {
      "parameterDefaults": { "timeout": 300 },
      "documents": {
        "settings": {
          "format": "json", "fileName": "appsettings.json", "template": {},
          "parameterProjections": [{ "parameterRef": "timeout", "path": "/Client/Timeout" }]
        }
      }
    },
    "scheduler": {
      "documents": {
        "settings": {
          "format": "json", "fileName": "appsettings.json", "template": {},
          "parameterProjections": [{ "parameterRef": "timeout", "path": "/Client/Timeout" }]
        }
      }
    }
  }
}
```

## Resolution and operator ownership

Resolve per consuming Component in ascending precedence. The last applicable assignment wins.

1. Application manifest default or evaluated expression.
2. Component manifest default.
3. Operator Application override in this Environment.
4. Operator Component override in this Environment and Application.

There is no Environment-wide assignment by parameter name. Without overrides the example gives 10, 300 and 30. An operator Application value of 120 and a worker override of 600 give 120, 600 and 120. Resetting the worker override restores 120. Resetting the Application override then restores the original defaults.

Replace objects atomically. Setting `batch` to `{"Size":500}` emits just that object. The omitted `Enabled` field disappears. Use separate parameters for independently controlled fields. No implicit merge, type conversion or null-as-reset.

Store versioned operator assignments outside ManifestRevision. Validate against an imported revision and retain logical scope across upgrades. Defaults are never copied into assignments. An unresolved value blocks Plan only where consumed. An orphaned or incompatible assignment must be corrected or explicitly reset before planning. Preserve the ability to reset a removed key. A new default applies only where no higher layer wins.

Expose authorized Host operations and API-only `habyctl parameter list|get|set|reset|apply`. Show the effective value and its origin, with layers in detailed inspection. Keep pending settings distinguishable from accepted generations. Support individual JSON files and atomic file-based apply for one Application. Omitted assignments are preserved. Only explicit reset removes an override.

```json
{
  "parameters": { "timeout": 120 },
  "components": { "worker": { "parameters": { "timeout": 600 } } }
}
```

## Planning, delivery and cost

Use one resolver for inspection and Plan. Read only the relevant assignments as one bounded set, independent of parameter count. Freeze the exact definitions through the manifest revision, resolved typed values, origins, expression context and assignment dependencies once per Plan. Reuse existing Check and locked Commit freshness checks, including insertion of a previously absent applicable override. A stale Plan must be recreated. After Commit use the frozen inputs across execution, materialization, restart and delivery. Never re-read current assignments for an accepted generation.

A write changes operator settings only. Apply effective changes through the normal configuration-only generation from an Applied baseline, including the existing Workload path when applicable. Preserve Resource identities, credentials, lifecycle authority and immutable previous documents. Keep existing no-op, authorization, publication and retirement rules.

Parameters are public configuration data within the authorized application flow. They may appear in Plans and previews. Never use them for credentials. Keep secret projections and confidential Bindings on their existing paths. Every delivery still requires authorization. Leave Profiles, Provider properties, Resource naming, Workload properties, Binding options and exports free of parameter evaluation. No new renderer, durable engine or recovery protocol.

Use [ADR-069](0069-simple-designs-and-execution-cost.md) and the existing [alpha compatibility policy](0033-development-compatibility-and-catalog-resets.md). Keep a single current model and preserve exact snapshot round-trips. Document any necessary fresh catalog explicitly. Never silently reset data.
