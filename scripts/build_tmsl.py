"""Writes the two TMSL scripts of the case (model/before.tmsl.json and model/after.tmsl.json).

The model is written for this case: a useful subset of Contoso V2 (Sales, Customer, Product, Store, Date),
read from the restored SQL Server database. "before" carries two things a model often brings along from
its source: a text line identifier (Sales Line ID) and an order key exposed as an attribute hierarchy.
"after" drops the identifier and hides the key from MDX (no attribute hierarchy). The measures are the
same in both.

Run: python scripts/build_tmsl.py
"""
import json
import pathlib

ROOT = pathlib.Path(__file__).resolve().parent.parent

MEASURES = [
    {
        "name": "Sales Amount",
        "expression": "SUMX ( Sales, Sales[Quantity] * Sales[Net Price] )",
        "formatString": "#,0.00",
    },
    {
        # The rule of the case: on any order line of five units or more, one unit is free.
        "name": "Promo Sales (original)",
        "expression": "SUMX (\n    Sales,\n    Sales[Net Price]\n        * IF ( Sales[Quantity] >= 5, Sales[Quantity] - 1, Sales[Quantity] )\n)",
        "formatString": "#,0.00",
    },
    {
        "name": "Promo Sales (rewritten)",
        "expression": "[Sales Amount]\n    - CALCULATE ( SUM ( Sales[Net Price] ), KEEPFILTERS ( Sales[Quantity] >= 5 ) )",
        "formatString": "#,0.00",
    },
    {
        # Deliberately wrong, kept to prove the gate: without KEEPFILTERS the filter on Quantity
        # replaces any filter the report puts on Quantity.
        "name": "Promo Sales (rejected)",
        "expression": "[Sales Amount]\n    - CALCULATE ( SUM ( Sales[Net Price] ), Sales[Quantity] >= 5 )",
        "formatString": "#,0.00",
    },
]


def col(name, data_type, source, **extra):
    c = {"name": name, "dataType": data_type, "sourceColumn": source, "summarizeBy": "none"}
    c.update(extra)
    return c


def table(name, columns, query, **extra):
    t = {
        "name": name,
        "columns": columns,
        "partitions": [{"name": name, "source": {"type": "query", "dataSource": "ContosoSQL", "query": query}}],
    }
    t.update(extra)
    return t


def model(variant):
    before = variant == "before"
    sales_cols = [
        col("Order Key", "int64", "OrderKey", **({} if before else {"isAvailableInMdx": False})),
        col("Line Number", "int64", "LineNumber", **({} if before else {"isAvailableInMdx": False})),
        col("Order Date", "dateTime", "OrderDate", formatString="yyyy-mm-dd"),
        col("Customer Key", "int64", "CustomerKey", isHidden=True),
        col("Store Key", "int64", "StoreKey", isHidden=True),
        col("Product Key", "int64", "ProductKey", isHidden=True),
        col("Quantity", "int64", "Quantity"),
        col("Unit Price", "decimal", "UnitPrice"),
        col("Net Price", "decimal", "NetPrice"),
        col("Currency Code", "string", "CurrencyCode"),
        col("Exchange Rate", "double", "ExchangeRate"),
    ]
    sales_select = ("SELECT OrderKey, LineNumber, OrderDate, CustomerKey, StoreKey, ProductKey, Quantity, "
                    "UnitPrice, NetPrice, CurrencyCode, ExchangeRate")
    if before:
        sales_cols.append(col("Sales Line ID", "string", "SalesLineID"))
        sales_select += (", CONCAT(CAST(OrderKey AS varchar(20)), '-', CAST(LineNumber AS varchar(10))) AS SalesLineID")
    sales_select += " FROM Data.Sales"

    tables = [
        table("Sales", sales_cols, sales_select, measures=MEASURES),
        table("Customer", [
            col("Customer Key", "int64", "CustomerKey", isHidden=True),
            col("Continent", "string", "Continent"),
            col("Country", "string", "CountryFull"),
            col("City", "string", "City"),
        ], "SELECT CustomerKey, Continent, CountryFull, City FROM Data.Customer"),
        table("Product", [
            col("Product Key", "int64", "ProductKey", isHidden=True),
            col("Product Name", "string", "ProductName"),
            col("Brand", "string", "Brand"),
            col("Category", "string", "CategoryName"),
            col("Subcategory", "string", "SubCategoryName"),
        ], "SELECT ProductKey, ProductName, Brand, CategoryName, SubCategoryName FROM Data.Product"),
        table("Store", [
            col("Store Key", "int64", "StoreKey", isHidden=True),
            col("Store Code", "int64", "StoreCode"),
            col("Country", "string", "CountryName"),
            col("State", "string", "State"),
            col("Open Date", "dateTime", "OpenDate", formatString="yyyy-mm-dd"),
            col("Close Date", "dateTime", "CloseDate", formatString="yyyy-mm-dd"),
        ], "SELECT StoreKey, StoreCode, CountryName, State, OpenDate, CloseDate FROM Data.Store"),
        table("Date", [
            col("Date", "dateTime", "Date", isKey=True, formatString="yyyy-mm-dd"),
            col("Year", "int64", "Year"),
            col("Year Month", "string", "YearMonth", sortByColumn="Year Month Number"),
            col("Year Month Number", "int64", "YearMonthNumber", isHidden=True),
            col("Month Number", "int64", "MonthNumber"),
        ], "SELECT Date, Year, YearMonth, YearMonthNumber, MonthNumber FROM Data.Date", dataCategory="Time"),
    ]
    relationships = [
        {"name": "Sales_Customer", "fromTable": "Sales", "fromColumn": "Customer Key", "toTable": "Customer", "toColumn": "Customer Key"},
        {"name": "Sales_Product", "fromTable": "Sales", "fromColumn": "Product Key", "toTable": "Product", "toColumn": "Product Key"},
        {"name": "Sales_Store", "fromTable": "Sales", "fromColumn": "Store Key", "toTable": "Store", "toColumn": "Store Key"},
        {"name": "Sales_Date", "fromTable": "Sales", "fromColumn": "Order Date", "toTable": "Date", "toColumn": "Date"},
    ]
    return {
        "createOrReplace": {
            "object": {"database": "{{DB}}"},
            "database": {
                "name": "{{DB}}",
                "compatibilityLevel": 1600,
                "model": {
                    "culture": "en-US",
                    "dataSources": [{
                        "type": "provider",
                        "name": "ContosoSQL",
                        "provider": "System.Data.SqlClient",
                        "connectionString": "{{SQL_CONNECTION}}",
                        "impersonationMode": "impersonateServiceAccount",
                    }],
                    "tables": tables,
                    "relationships": relationships,
                },
            },
        }
    }


def main():
    for variant in ("before", "after"):
        path = ROOT / "model" / f"{variant}.tmsl.json"
        path.write_text(json.dumps(model(variant), indent=2) + "\n", encoding="utf-8")
        print("wrote", path.relative_to(ROOT))
    refresh = {"refresh": {"type": "full", "objects": [{"database": "{{DB}}"}]}}
    (ROOT / "model" / "refresh.tmsl.json").write_text(json.dumps(refresh, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
