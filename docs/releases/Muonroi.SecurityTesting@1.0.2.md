# Muonroi.SecurityTesting 1.0.2

## Fixed
- Boundary runner no longer counts a deliberate typed HTTP 503
  (JSON body with machine-readable `errorCode`, e.g.
  `pdf.enterprise_designer_unavailable`) as an unhandled 5xx.
  Bare 503, stack-trace 503, and every other 5xx still count.

## Breaking changes
- None. Behavior change only: handled feature/config-gate 503
  responses with a typed error code are not crash findings.

## Deprecated (Obsolete) APIs
- None.
