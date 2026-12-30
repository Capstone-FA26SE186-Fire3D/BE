# Monthly service revenue for trainee AI

Migration `20261230120000_AiSubsidyRevenue` starts with no verified revenue. A paid quotation by itself contributes zero. The AI budget gate uses `ai_subsidy_limit(organization_id, month_start)` with the first day of a Vietnam calendar month. Only the gate owner can call this helper. Learners have no access to the evidence, amounts or allocation.

## Reconcile a payment

1. Match a signed, applied PayOS payment to the settled bank record, invoice and provisioned Building line. Check whether the payment was a test. The existing ledger has no environment marker, so the PlatformAdmin must verify this externally. Leave unknown payments unconfirmed.
2. For each real service line, determine the service component after discounts and before tax. Exclude separately priced AI units, including any AI portion of a bundled upgrade. If the split cannot be verified, leave it unconfirmed. Use a reference to the supporting record, without credentials, personal details or bank account numbers.
3. Send `POST /api/admin/ai/revenue/{quotationItemId}` with the PlatformAdmin session and a unique `Idempotency-Key`. The request below confirms a line worth 60 million VND in service revenue.

```json
{
  "expectedRevision": 0,
  "classification": "Real",
  "serviceVnd": 60000000,
  "refundedVnd": 0,
  "evidenceReference": "settlement-2027-02-001/line-1"
}
```

A successful response returns the revision, quotation item, payment transaction, organization, classification, service interval and net amount. Keep the receipt for corrections. Retrying the same key and body returns the original result. A changed request with the same key or a stale revision returns 409.

Use a new key and the last revision for each correction. Both monetary fields are absolute whole VND values. For a refund of 6 million on the example line, submit revision 1, the original 60 million service amount, a cumulative refund of 6 million and the refund evidence reference. The replacement net amount is 54 million. The gate records the verifier and evidence, rebuilds the monthly allocations and serializes changes with subsidy reservations. Refunds reduce historical and future allocations over the original service period. They do not reverse AI costs already incurred or cancel existing holds. This procedure records a completed refund and never initiates a payment.

For a known test payment, submit `classification = Test` with both amounts zero and evidence. This permanently excludes **every line of that transaction** and removes any credits previously attributed to it. The classification has no effect on routing trainee requests to a test budget.

## Eligibility and rounding

The server matches the payment request, signed transaction, quotation, provisioned item and entitlement by their stored identifiers, organization, amount and VND currency. It verifies the sum of line totals against the invoice excluding tax. An amount above the discounted line total or a refund above the confirmed service component returns 422. Standalone AI top-ups, trials and incomplete or unmatched payments are ineligible.

New purchases and renewals use their actual provisioned periods, including shifts due to late payment. An upgrade contributes only its verified incremental service component from the later of entitlement start and upgrade effective time through the original entitlement end. The original line remains separate.

Intervals include the start and exclude the end. In `Asia/Ho_Chi_Minh`, each complete calendar month has weight 1. A partial month has weight equal to the covered duration divided by the duration of that calendar month. For each month, floor the net amount times the cumulative weight through that month divided by total weight. Subtract the preceding cumulative floor to allocate whole VND and preserve the exact total.

Sum the current allocations across all lines of one organization in one month, then divide by 20 and round down. Six full months at 60 million give 10 million per month and a monthly ceiling of 500,000 VND. After the example refund, the ceiling is 450,000 VND. Test coverage lives in `Fire3D/Fire3D.AuthTests/AiSubsidyRevenueTests.cs` and uses a disposable PostgreSQL database and fake PayOS provider.
