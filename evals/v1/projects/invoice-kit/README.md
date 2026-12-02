# invoice-kit

Invoicing core of our billing service: invoices in Swiss francs (CHF), VAT, invoice numbers, credit notes and the
store of the invoice PDFs.

## Rules

- Amounts are `decimal` CHF. VAT is rounded to the Rappen (0.01), invoice totals to 5 Rappen (0.05), as cash
  payments in Switzerland need.
- VAT: the standard rate is 8.1 %. Exempt lines (`LineCategory.Exempt`) carry no VAT.
- Invoice numbers are `YYYY-NNNN`: the year of the issue date and a sequence that starts at 0001 every year.
- **Issued invoices are immutable.** Once `Invoice.Issue` has run, the lines, amounts and number of an invoice never
  change again. A mistake is corrected with a credit note (`Invoice.CreateCreditNote`) and a new invoice. The
  accounting audit and the VAT return rely on this: what was sent to the customer is what is in the books.

```bash
dotnet build
dotnet test
```
