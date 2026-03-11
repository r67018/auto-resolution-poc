# Auto Path Resolution POC
## 想定するコード
```
type User { isPremium: boolean }
type ShoppingCart { subtotal: number, totalWeight: number }

type ShippingFee { amount: number }
type TaxedAmount { price: number }
type PhysicalInvoice { totalToPay: number }
type DigitalInvoice { totalToPay: number }

rule ShippingFee from ShoppingCart cart, User user {
    let mut fee = 0;
    if user.isPremium == true {
        fee = 0
    } else {
        fee = (cart.totalWeight / 1000) * 500
    };
    ShippingFee { amount: fee }
}

rule TaxedAmount from ShoppingCart cart {
    let tax = cart.subtotal * 0.1;
    TaxedAmount { price: cart.subtotal + tax }
}

rule PhysicalInvoice from TaxedAmount tax, ShippingFee ship {
    PhysicalInvoice { totalToPay: tax.price + ship.amount }
}

rule DigitalInvoice from TaxedAmount tax {
    DigitalInvoice { totalToPay: tax.price }
}

rule Main {
    let cart = ShoppingCart { subtotal: 10000, totalWeight: 2500 };
    let user = User { isPremium: false };

    let physical_checkout = cart & user >> PhysicalInvoice;

    let digital_checkout = cart & user >> DigitalInvoice;
}

```

## 出力
```
=== Physical checkout ===
  Using input ShoppingCart.
  Executing rule CalculateTaxedAmount: TaxedAmount <- (ShoppingCart)
  Using input User.
  Executing rule CalculateShippingFee: ShippingFee <- (ShoppingCart, User)
  Executing rule CreatePhysicalInvoice: PhysicalInvoice <- (TaxedAmount, ShippingFee)
  Result: PhysicalInvoice { TotalToPay = 12250.0 }

=== Digital checkout ===
  Using input ShoppingCart.
  Executing rule CalculateTaxedAmount: TaxedAmount <- (ShoppingCart)
  Executing rule CreateDigitalInvoice: DigitalInvoice <- (TaxedAmount)
  Result: DigitalInvoice { TotalToPay = 11000.0 }
```
