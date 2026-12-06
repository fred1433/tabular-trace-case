-- Parameters of the filter contexts, chosen from the data and not by hand:
--   YEARS       the two years with the most sales lines (context 2)
--   STORE_KEY   the closed store with the most sales lines whose next year exists in the Date table (context 3)
--   EMPTY_YEAR  that next year, in which the store sold nothing
SET NOCOUNT ON;
DECLARE @years varchar(50), @store int, @year int;
SELECT @years = STRING_AGG(CAST(Y AS varchar(4)), ', ') WITHIN GROUP (ORDER BY Y)
FROM (SELECT TOP 2 YEAR(OrderDate) AS Y FROM Data.Sales GROUP BY YEAR(OrderDate) ORDER BY COUNT_BIG(*) DESC, YEAR(OrderDate) DESC) t;
WITH closed AS (
    SELECT st.StoreKey, COUNT_BIG(*) AS N, YEAR(MAX(s.OrderDate)) + 1 AS NextYear
    FROM Data.Store st JOIN Data.Sales s ON s.StoreKey = st.StoreKey
    WHERE st.CloseDate IS NOT NULL
    GROUP BY st.StoreKey
)
SELECT TOP 1 @store = c.StoreKey, @year = c.NextYear
FROM closed c
WHERE EXISTS (SELECT 1 FROM Data.[Date] d WHERE d.[Year] = c.NextYear)
ORDER BY c.N DESC, c.StoreKey;
SELECT @years AS YEARS, @store AS STORE_KEY, @year AS EMPTY_YEAR;
