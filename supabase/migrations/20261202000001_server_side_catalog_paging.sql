-- Server-side keyset pagination, filtering, and facet counts for ArtFind catalog.
-- Enables Blazor WebAssembly to load 1 page at a time (e.g., 24 artists) instead of
-- downloading the entire artists table upfront.

create index if not exists idx_artists_open_keyset
  on public.artists (last_verified_at desc, id desc)
  where commission_status = 'open';

create index if not exists idx_source_profiles_platform_artist
  on public.source_profiles (lower(platform), artist_id);

-- 1. Keyset-paginated artist search & filter RPC
create or replace function public.search_artists_page(
  p_query text default null,
  p_style_tags text[] default null,
  p_category text default null,
  p_max_budget integer default null,
  p_source_platform text default null,
  p_page_type text default null,
  p_include_nsfw boolean default false,
  p_cursor_verified_at timestamptz default null,
  p_cursor_id uuid default null,
  p_limit integer default 24
)
returns jsonb
language sql
stable
security invoker
as $$
with params as (
  select
    nullif(trim(coalesce(p_query, '')), '') as q,
    greatest(1, least(coalesce(p_limit, 24), 60)) as lim
),
filtered as (
  select a.*
  from public.artists a, params p
  where a.commission_status = 'open'
    and (p_include_nsfw or a.content_rating = 'sfw')
    and (
      p_style_tags is null
      or cardinality(p_style_tags) = 0
      or a.style_tags @> p_style_tags
    )
    and (
      p_category is null
      or trim(p_category) = ''
      or a.category_tags @> array[lower(trim(p_category))]
    )
    and (
      p_max_budget is null
      or (a.price_min_usd is not null and a.price_min_usd <= p_max_budget)
    )
    and (
      p_page_type is null
      or trim(p_page_type) = ''
      or lower(a.artist_page_type) = lower(trim(p_page_type))
    )
    and (
      p_source_platform is null
      or trim(p_source_platform) = ''
      or exists (
        select 1
        from public.source_profiles sp
        where sp.artist_id = a.id
          and lower(sp.platform) = lower(trim(p_source_platform))
      )
    )
    and (
      p.q is null
      or a.search_tsv @@ websearch_to_tsquery('english', p.q)
      or a.display_name ilike '%' || p.q || '%'
      or a.bio_snippet ilike '%' || p.q || '%'
      or a.source_handle ilike '%' || p.q || '%'
      or exists (
        select 1 from unnest(a.style_tags) t where t ilike '%' || p.q || '%'
      )
      or exists (
        select 1 from unnest(a.category_tags) t where t ilike '%' || p.q || '%'
      )
    )
),
total as (
  select count(*)::int as cnt from filtered
),
paged_plus_one as (
  select f.*
  from filtered f, params p
  where (
    p_cursor_verified_at is null
    or (f.last_verified_at, f.id) < (p_cursor_verified_at, coalesce(p_cursor_id, 'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid))
  )
  order by f.last_verified_at desc, f.id desc
  limit (select lim + 1 from params)
),
has_more as (
  select (count(*) > (select lim from params)) as flag from paged_plus_one
),
page_rows as (
  select *
  from paged_plus_one
  limit (select lim from params)
),
last_row as (
  select last_verified_at, id
  from page_rows
  order by last_verified_at asc, id asc
  limit 1
)
select jsonb_build_object(
  'total_count', (select cnt from total),
  'has_more', (select flag from has_more),
  'next_cursor_verified_at', case when (select flag from has_more) then (select last_verified_at from last_row) else null end,
  'next_cursor_id', case when (select flag from has_more) then (select id from last_row) else null end,
  'items', coalesce((
    select jsonb_agg(
      jsonb_build_object(
        'id', r.id,
        'display_name', r.display_name,
        'bio_snippet', r.bio_snippet,
        'avatar_url', r.avatar_url,
        'artist_page_url', r.artist_page_url,
        'artist_page_type', r.artist_page_type,
        'commission_status', r.commission_status,
        'content_rating', r.content_rating,
        'style_tags', r.style_tags,
        'category_tags', r.category_tags,
        'price_min_usd', r.price_min_usd,
        'price_max_usd', r.price_max_usd,
        'price_raw_text', r.price_raw_text,
        'source_platform', r.source_platform,
        'source_handle', r.source_handle,
        'source_profile_url', r.source_profile_url,
        'source_post_url', r.source_post_url,
        'last_verified_at', r.last_verified_at,
        'source_profiles', coalesce((
          select jsonb_agg(
            jsonb_build_object(
              'platform', sp.platform,
              'external_id', sp.external_id,
              'handle', sp.handle,
              'profile_url', sp.profile_url
            )
          )
          from public.source_profiles sp
          where sp.artist_id = r.id
        ), '[]'::jsonb),
        'artwork_previews', coalesce((
          select jsonb_agg(
            jsonb_build_object(
              'thumbnail_url', ap.thumbnail_url,
              'alt_text', ap.alt_text,
              'aspect_width', ap.aspect_width,
              'aspect_height', ap.aspect_height,
              'source_post_url', ap.source_post_url,
              'sort_order', ap.sort_order
            )
            order by ap.sort_order asc
          )
          from public.artwork_previews ap
          where ap.artist_id = r.id
        ), '[]'::jsonb)
      )
      order by r.last_verified_at desc, r.id desc
    )
    from page_rows r
  ), '[]'::jsonb)
);
$$;

-- 2. Lightweight facet counts RPC for style pills, tag browser, and active source platforms
create or replace function public.get_catalog_facets(
  p_include_nsfw boolean default false
)
returns jsonb
language sql
stable
security invoker
as $$
with open_artists as (
  select id, style_tags, category_tags
  from public.artists
  where commission_status = 'open'
    and (p_include_nsfw or content_rating = 'sfw')
)
select jsonb_build_object(
  'total_open', (select count(*)::int from open_artists),
  'styles', coalesce((
    select jsonb_agg(jsonb_build_object('tag', tag, 'count', cnt) order by cnt desc, tag asc)
    from (
      select lower(t) as tag, count(*)::int as cnt
      from open_artists, unnest(style_tags) as t
      group by lower(t)
    ) s
  ), '[]'::jsonb),
  'categories', coalesce((
    select jsonb_agg(jsonb_build_object('tag', tag, 'count', cnt) order by cnt desc, tag asc)
    from (
      select lower(t) as tag, count(*)::int as cnt
      from open_artists, unnest(category_tags) as t
      group by lower(t)
    ) c
  ), '[]'::jsonb),
  'platforms', coalesce((
    select jsonb_agg(jsonb_build_object('platform', platform, 'count', cnt) order by cnt desc, platform asc)
    from (
      select lower(sp.platform) as platform, count(distinct sp.artist_id)::int as cnt
      from open_artists oa
      join public.source_profiles sp on sp.artist_id = oa.id
      group by lower(sp.platform)
    ) p
  ), '[]'::jsonb)
);
$$;

grant execute on function public.search_artists_page(text, text[], text, integer, text, text, boolean, timestamptz, uuid, integer) to anon, authenticated;
grant execute on function public.get_catalog_facets(boolean) to anon, authenticated;
