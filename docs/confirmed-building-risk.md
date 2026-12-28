# Risk snapshots in facility confirmations (#265, part 1)

Apply ConfirmedBuildingRiskGroup after the previous migrations. No confirmation or idempotency receipt is rewritten.
New confirmations capture riskGroup and riskRuleVersion on the server in the same transaction as the IFC evidence.
ND105-2025-PLII-v1 identifies the two existing Review 3 rules. A null group with this version means the input was insufficient.
The version is an application identifier. The parity tests compare it with the shipped classification rules, without asserting legal compliance.

GET /api/buildings/{id}/facility-confirmations returns both fields on current and on each history item.
Old rows have nulls for both. Replays of original receipts preserve their original payload, which can omit the new fields.

GET /api/buildings/{id}/plan-dossier returns hazard.confirmationId and hazard.riskRuleVersion with the saved group
while the selected revision and source fingerprint remain current. A current legacy confirmation keeps its unknown group.
Without a current confirmation for the selected source, the dossier uses the current building declaration and live rules.

## Reviewed categories (#265, part 2)

Apply `20261228130000_ReviewedBuildingCategories` after `20261227130000_ConfirmedBuildingRiskGroup` and before deploying the new API.
The migration imports the two existing rules, preserves hidden states and adds a nullable category_version_id to confirmations.
New confirmations keep the baseline identifier above for the imported rules. Later rules use the immutable version UUID.
The confirmation ETag changes when the effective rule changes. Old confirmations remain current until their source changes.
See [the admin and FE handoff](building-category-review.md) for the review and activation flows.
