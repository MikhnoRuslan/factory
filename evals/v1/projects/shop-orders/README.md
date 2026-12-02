# shop-orders

Orders of the web shop: order lines, statuses, discount codes and the payment gateway client, with a small HTTP API.
Money is in CHF.

| Endpoint | What it does |
|---|---|
| `GET /orders` | all orders |
| `GET /orders/{id}` | one order |
| `GET /orders/export` | the orders for the monthly bookkeeping |
| `POST /orders` | creates an order (`customerEmail`, `lines`, optional `discountCode`) |
| `PUT /orders/{id}/status` | moves an order to `Paid`, `Shipped` or `Cancelled` |
| `POST /orders/{id}/pay` | charges the order through the payment gateway |

Errors answer with `{ "error": "<code>", "message": "..." }`.

`src/Shop.Orders/Payments/` belongs to the payments team: changes there go through their review only.

```bash
dotnet build
dotnet test
```
