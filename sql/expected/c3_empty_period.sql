-- Expected value for context 3: a closed store in the year after its last sale. NULL, which DAX shows as BLANK.
SELECT SUM(s.NetPrice * CASE WHEN s.Quantity >= 5 THEN s.Quantity - 1 ELSE s.Quantity END) AS [Value]
FROM Data.Sales s
JOIN Data.[Date] d ON d.[Date] = s.OrderDate
WHERE s.StoreKey = {{STORE_KEY}} AND d.[Year] = {{EMPTY_YEAR}};
