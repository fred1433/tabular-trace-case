-- Shape of the restored data (counts only).
SELECT 'year' AS [What], CAST(YEAR(OrderDate) AS varchar(10)) AS [Key], COUNT_BIG(*) AS [Rows] FROM Data.Sales GROUP BY YEAR(OrderDate)
UNION ALL SELECT 'quantity', CAST(Quantity AS varchar(10)), COUNT_BIG(*) FROM Data.Sales GROUP BY Quantity
UNION ALL SELECT 'orders', 'distinct OrderKey', COUNT_BIG(DISTINCT OrderKey) FROM Data.Sales
UNION ALL SELECT 'continent', c.Continent, COUNT_BIG(*) FROM Data.Sales s JOIN Data.Customer c ON c.CustomerKey = s.CustomerKey GROUP BY c.Continent
UNION ALL SELECT 'date range', CAST(MIN([Date]) AS varchar(10)) + ' to ' + CAST(MAX([Date]) AS varchar(10)), COUNT_BIG(*) FROM Data.[Date];
