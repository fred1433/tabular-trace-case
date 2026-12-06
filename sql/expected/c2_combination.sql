-- Expected values for context c2, computed by SQL Server from the source rows, independently of DAX.
-- The rule: on any order line of five units or more, one unit is free.
SELECT
    d.[Year] AS [Year],
    st.CountryName AS [Country],
    GROUPING(d.[Year]) AS [Year Total],
    GROUPING(st.CountryName) AS [Country Total],
    SUM(s.NetPrice * CASE WHEN s.Quantity >= 5 THEN s.Quantity - 1 ELSE s.Quantity END) AS [Value]
FROM Data.Sales s
JOIN Data.Store st ON st.StoreKey = s.StoreKey
JOIN Data.[Date] d ON d.[Date] = s.OrderDate
JOIN Data.Customer c ON c.CustomerKey = s.CustomerKey
WHERE c.Continent = N'Europe' AND d.[Year] IN ({{YEARS}}) AND s.Quantity IN (4, 5, 6)
GROUP BY ROLLUP (d.[Year], st.CountryName);
