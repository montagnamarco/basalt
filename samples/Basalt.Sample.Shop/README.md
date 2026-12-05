# THREAD — Visual Basic MVC shop

A complete, deliberately small ASP.NET Core MVC demonstration written in VB.NET,
with Basalt `.vbhtml` views and a SQLite database. It is independent of the IDE
and is not added to `Basalt.slnx`.

```sh
dotnet run --project samples/Basalt.Sample.Shop --urls http://localhost:5088
```

Open http://localhost:5088. No database server, migrations, account seed, Node
or frontend build is needed. The first run creates `App_Data/shop.db` and seeds
three T-shirts. Register your own email and a password of at least 10 characters.

- Catalog with local illustrative photographs, sizes XS–XXL and White/Black/Blue variants.
- Session cart, up to 10 items per variant, remove items and server-calculated totals.
- Registration, login and logout using ASP.NET Core password hashing and authentication cookies.
- Authenticated checkout with name and delivery address; cash on delivery only, free shipping.
- Atomic SQLite orders and order lines, including the purchased name, variant and price.
- POST forms protected by antiforgery tokens; parameterized database commands.

The interface is Italian. Orders are demonstrations: nothing is charged or
shipped. The cart lives in memory for the browser session and is lost when the
server restarts; users and orders persist in SQLite. Logout clears the cart.
Submitting checkout again after it succeeds finds an empty cart.

To reset the sample, stop it and delete `App_Data/`. To use a separate database,
set `Shop__DatabasePath` to an absolute file path (its parent directory must exist).
Do not use real personal information. Production operation would also require
HTTPS deployment, email verification and recovery, login abuse protection,
stock management and an order fulfilment workflow.

## Verification

After building, run the HTTP smoke test (Python 3, standard library only):

```sh
dotnet build samples/Basalt.Sample.Shop
python3 samples/Basalt.Sample.Shop/smoke_test.py
```

It starts the application with a temporary SQLite database, exercises registration,
login, variants, cart removal and checkout, checks antiforgery and unauthorized
requests, and inspects the persisted order and password hash. It stops the server
and removes its temporary database afterwards.

## Photographs

Illustrative photographs from Unsplash, bundled locally so the demo works offline:

- https://images.unsplash.com/photo-1521572163474-6864f9cf17ab
- https://images.unsplash.com/photo-1503341504253-dff4815485f1
- https://images.unsplash.com/photo-1583743814966-8936f5b7be1a

The photographs illustrate the collection; they are not separate photographs
of every size or colour. See the [Unsplash license](https://unsplash.com/license).
