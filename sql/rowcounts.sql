-- Rows in each source table, counted by SQL Server on the restored database.
SELECT 'Sales' AS [Table], COUNT_BIG(*) AS [Rows] FROM Data.Sales
UNION ALL SELECT 'Customer', COUNT_BIG(*) FROM Data.Customer
UNION ALL SELECT 'Product', COUNT_BIG(*) FROM Data.Product
UNION ALL SELECT 'Store', COUNT_BIG(*) FROM Data.Store
UNION ALL SELECT 'Date', COUNT_BIG(*) FROM Data.[Date];
