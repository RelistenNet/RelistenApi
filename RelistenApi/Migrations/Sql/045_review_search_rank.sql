CREATE INDEX CONCURRENTLY IF NOT EXISTS source_reviews_rank_idx
ON public.source_reviews (rating DESC NULLS LAST, length(coalesce(title || ' — ', '') || review) DESC, uuid)
WHERE rating >= 10;
