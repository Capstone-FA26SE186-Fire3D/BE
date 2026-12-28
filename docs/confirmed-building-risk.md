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
On a rule update introduce a new rule function and identifier, switch the confirmation write path, and retain previous history.
Category approval and activation of additional building types remain outside part 1.