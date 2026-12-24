(function () {
    'use strict';

    var STORAGE_URL_KEY = 'ualampa_backend_url';
    var STORAGE_LAST_WATCHED_KEY = 'ualampa_last_watched';
    var WATCHED_PERCENT_THRESHOLD = 90;
    var MAX_ALT_CACHE_SIZE = 50;
    var altTitlesCache = {};
    var altTitlesCacheKeys = [];

    function getBackendUrl() {
        var saved = Lampa.Storage.get(STORAGE_URL_KEY, '');
        if (!saved) {
            return '';
        }
        return String(saved).replace(/\/+$/, '');
    }

    function registerSettings() {
        Lampa.SettingsApi.addComponent({
            component: 'ualampa',
            name: 'UA Lampa',
            icon: '<svg viewBox="0 0 24 24" fill="currentColor"><path d="M8 5v14l11-7z"/></svg>'
        });

        Lampa.SettingsApi.addParam({
            component: 'ualampa',
            param: {
                name: STORAGE_URL_KEY,
                type: 'input',
                values: '',
                default: ''
            },
            field: {
                name: 'Адреса бекенду',
                description: 'Наприклад: http://192.168.0.193:5000'
            },
            onChange: function (value) {
                Lampa.Storage.set(STORAGE_URL_KEY, value);
                Lampa.Settings.update();
            }
        });
    }

    function isSeriesCard(movie) {
        if (!movie) {
            return false;
        }
        return Boolean(movie.first_air_date || movie.original_name);
    }

    function padTwoDigits(number) {
        var value = Number(number) || 0;
        if (value < 10) {
            return '0' + String(value);
        }
        return String(value);
    }

    function getLastWatchedMap() {
        var map = Lampa.Storage.get(STORAGE_LAST_WATCHED_KEY, {});
        if (!map || typeof map !== 'object') {
            return {};
        }
        return map;
    }

    function getLastWatched(movie) {
        if (!movie || !movie.id) {
            return null;
        }
        var map = getLastWatchedMap();
        var entry = map[String(movie.id)];
        if (!entry) {
            return null;
        }
        return entry;
    }

    function saveLastWatched(movie, season, episode, stream) {
        if (!movie || !movie.id) {
            return;
        }
        var map = getLastWatchedMap();
        map[String(movie.id)] = {
            season: Number(season) || 1,
            episode: Number(episode) || 1,
            source: stream.source || '',
            voiceLabel: stream.voiceLabel || '',
            updatedAt: Date.now()
        };
        Lampa.Storage.set(STORAGE_LAST_WATCHED_KEY, map);
    }

    function getTimelineBaseTitle(movie) {
        if (movie.original_name) {
            return String(movie.original_name);
        }
        if (movie.original_title) {
            return String(movie.original_title);
        }
        if (movie.name) {
            return String(movie.name);
        }
        if (movie.title) {
            return String(movie.title);
        }
        return String(movie.id || '');
    }

    function buildTimelineHash(movie, isSeries, season, episode) {
        if (typeof Lampa === 'undefined' || !Lampa.Utils || !Lampa.Utils.hash) {
            return '';
        }
        var baseTitle = getTimelineBaseTitle(movie);
        if (isSeries) {
            var separator = '';
            if (season > 10) {
                separator = ':';
            }
            return Lampa.Utils.hash(String(season) + separator + String(episode) + baseTitle);
        }
        return Lampa.Utils.hash(baseTitle);
    }

    function getTimelineView(movie, isSeries, season, episode) {
        if (typeof Lampa === 'undefined' || !Lampa.Timeline || !Lampa.Timeline.view) {
            return null;
        }
        var hash = buildTimelineHash(movie, isSeries, season, episode);
        if (!hash) {
            return null;
        }
        return Lampa.Timeline.view(hash);
    }

    function getTimelinePercent(timeline) {
        if (!timeline) {
            return 0;
        }
        if (typeof timeline.percent === 'number' && timeline.percent > 0) {
            return Math.min(100, Math.round(timeline.percent));
        }
        if (timeline.duration > 0 && timeline.time > 0) {
            return Math.min(100, Math.round((timeline.time / timeline.duration) * 100));
        }
        return 0;
    }

    function formatTime(totalSeconds) {
        var secondsValue = Math.max(0, Math.floor(Number(totalSeconds) || 0));
        var hours = Math.floor(secondsValue / 3600);
        var minutes = Math.floor((secondsValue % 3600) / 60);
        var seconds = secondsValue % 60;
        if (hours > 0) {
            return String(hours) + ':' + padTwoDigits(minutes) + ':' + padTwoDigits(seconds);
        }
        return padTwoDigits(minutes) + ':' + padTwoDigits(seconds);
    }

    function formatTimelineLabel(timeline) {
        if (!timeline) {
            return '';
        }
        var percent = getTimelinePercent(timeline);
        if (percent <= 0) {
            return '';
        }
        if (percent >= WATCHED_PERCENT_THRESHOLD) {
            return '✓ Переглянуто';
        }
        if (timeline.time > 0) {
            return '▶ ' + formatTime(timeline.time) + ' (' + String(percent) + '%)';
        }
        return '▶ ' + String(percent) + '%';
    }

    function getSeasonEpisodeCount(movie, seasonNumber) {
        if (movie && Array.isArray(movie.seasons)) {
            for (var i = 0; i < movie.seasons.length; i++) {
                var seasonInfo = movie.seasons[i];
                if (seasonInfo && Number(seasonInfo.season_number) === Number(seasonNumber)) {
                    var count = Number(seasonInfo.episode_count) || 0;
                    if (count > 0) {
                        return Math.min(count, 100);
                    }
                }
            }
        }
        return 30;
    }

    function getSeasonCount(movie) {
        var maxSeasons = Number(movie && movie.number_of_seasons) || 0;
        if (maxSeasons <= 0 && movie && Array.isArray(movie.seasons)) {
            for (var i = 0; i < movie.seasons.length; i++) {
                var seasonInfo = movie.seasons[i];
                if (seasonInfo && Number(seasonInfo.season_number) > maxSeasons) {
                    maxSeasons = Number(seasonInfo.season_number);
                }
            }
        }
        if (maxSeasons <= 0) {
            maxSeasons = 10;
        }
        return Math.min(maxSeasons, 50);
    }

    function buildSeasonSubtitle(movie, seasonNumber, lastWatched) {
        var episodeCount = getSeasonEpisodeCount(movie, seasonNumber);
        var watchedCount = 0;
        var startedCount = 0;

        for (var ep = 1; ep <= episodeCount; ep++) {
            var timeline = getTimelineView(movie, true, seasonNumber, ep);
            var percent = getTimelinePercent(timeline);
            if (percent >= WATCHED_PERCENT_THRESHOLD) {
                watchedCount = watchedCount + 1;
            } else if (percent > 0) {
                startedCount = startedCount + 1;
            }
        }

        var parts = [];
        if (watchedCount > 0) {
            parts.push('Переглянуто: ' + String(watchedCount) + '/' + String(episodeCount));
        } else if (startedCount > 0) {
            parts.push('Розпочато: ' + String(startedCount) + '/' + String(episodeCount));
        }

        if (lastWatched && Number(lastWatched.season) === Number(seasonNumber)) {
            var lastLabel = 'Остання: серія ' + String(lastWatched.episode);
            if (lastWatched.source) {
                lastLabel = lastLabel + ' (' + String(lastWatched.source) + ')';
            }
            parts.push(lastLabel);
        }

        if (parts.length === 0) {
            return 'Серій: ' + String(episodeCount);
        }
        return parts.join(' • ');
    }

    function addToHistory(movie) {
        if (!movie || typeof Lampa === 'undefined' || !Lampa.Favorite || !Lampa.Favorite.add) {
            return;
        }
        try {
            Lampa.Favorite.add('history', movie, 100);
        } catch (err) {
        }
    }

    function buildPlayerTitle(title, isSeries, season, episode, stream) {
        var suffix = ' (' + String(stream.source || '') + ' ' + String(stream.quality || '') + ')';
        if (isSeries) {
            return title + ' S' + padTwoDigits(season) + 'E' + padTwoDigits(episode) + suffix;
        }
        return title + suffix;
    }

    function playSelectedStream(movie, isSeries, season, episode, stream, title) {
        var timeline = getTimelineView(movie, isSeries, season, episode);
        var playItem = {
            title: buildPlayerTitle(title, isSeries, season, episode, stream),
            url: stream.url
        };

        if (timeline) {
            playItem.timeline = timeline;
        }

        addToHistory(movie);
        saveLastWatched(movie, season, episode, stream);

        Lampa.Player.play(playItem);
        Lampa.Player.playlist([playItem]);

        if (Lampa.Player.callback) {
            Lampa.Player.callback(function () {
                Lampa.Controller.toggle('full_start');
            });
        }
    }

    function saveAltTitlesToCache(cacheKey, titles) {
        if (!Object.prototype.hasOwnProperty.call(altTitlesCache, cacheKey)) {
            altTitlesCacheKeys.push(cacheKey);
            if (altTitlesCacheKeys.length > MAX_ALT_CACHE_SIZE) {
                var oldestKey = altTitlesCacheKeys.shift();
                delete altTitlesCache[oldestKey];
            }
        }
        altTitlesCache[cacheKey] = titles;
    }

    function extractAlternativeTitles(data, primaryTitle, originalTitle) {
        var list = [];
        if (data && Array.isArray(data.results)) {
            list = data.results;
        } else if (data && Array.isArray(data.titles)) {
            list = data.titles;
        }

        var uaTitles = [];
        var otherTitles = [];
        var seen = {};
        var primaryLower = String(primaryTitle || '').trim().toLowerCase();
        var originalLower = String(originalTitle || '').trim().toLowerCase();

        for (var i = 0; i < list.length; i++) {
            var item = list[i];
            if (!item || !item.title) {
                continue;
            }

            var cleaned = String(item.title).trim();
            var lower = cleaned.toLowerCase();
            if (cleaned.length < 2 || lower === primaryLower || lower === originalLower || seen[lower]) {
                continue;
            }

            if (item.iso_3166_1 === 'UA') {
                seen[lower] = true;
                uaTitles.push(cleaned);
            } else if (item.iso_3166_1 === 'US' || item.iso_3166_1 === 'GB') {
                seen[lower] = true;
                otherTitles.push(cleaned);
            }
        }

        return uaTitles.concat(otherTitles).slice(0, 5);
    }

    function fetchAlternativeTitles(movie, mediaType, primaryTitle, originalTitle, callback) {
        var finished = false;
        var timerId = null;

        function finish(result) {
            if (finished) {
                return;
            }
            finished = true;
            if (timerId !== null) {
                clearTimeout(timerId);
                timerId = null;
            }
            callback(result);
        }

        if (!movie || !movie.id || typeof Lampa === 'undefined' || !Lampa.TMDB || !Lampa.TMDB.api || !Lampa.TMDB.key || !Lampa.Reguest) {
            finish([]);
            return;
        }

        var cacheKey = mediaType + ':' + String(movie.id);
        if (Object.prototype.hasOwnProperty.call(altTitlesCache, cacheKey)) {
            finish(altTitlesCache[cacheKey]);
            return;
        }

        var endpointType = 'movie';
        if (mediaType === 'tv') {
            endpointType = 'tv';
        }

        var url = Lampa.TMDB.api(endpointType + '/' + movie.id + '/alternative_titles?api_key=' + Lampa.TMDB.key());
        timerId = setTimeout(function () {
            finish([]);
        }, 1200);

        try {
            var network = new Lampa.Reguest();
            network.timeout(1000);
            network.silent(url, function (data) {
                var parsed = extractAlternativeTitles(data, primaryTitle, originalTitle);
                saveAltTitlesToCache(cacheKey, parsed);
                finish(parsed);
            }, function () {
                finish([]);
            });
        } catch (err) {
            finish([]);
        }
    }

    function formatSlowSourcesLabel(slowSources) {
        if (!Array.isArray(slowSources) || slowSources.length === 0) {
            return '';
        }
        return slowSources.join(', ');
    }

    function buildUniqueNewStreams(existingStreams, incomingStreams) {
        var seenUrls = {};
        var i = 0;

        for (i = 0; i < existingStreams.length; i++) {
            seenUrls[String(existingStreams[i].url || '').toLowerCase()] = true;
        }

        var added = [];
        for (i = 0; i < incomingStreams.length; i++) {
            var urlKey = String(incomingStreams[i].url || '').toLowerCase();
            if (!urlKey || seenUrls[urlKey]) {
                continue;
            }
            seenUrls[urlKey] = true;
            added.push(incomingStreams[i]);
        }

        return added;
    }

    function showStreamsSelect(baseUrl, movie, isSeries, season, episode, title, fullQuery, streams, slowSources, allowSlowSearch) {
        var timeline = getTimelineView(movie, isSeries, season, episode);
        var statusLabel = formatTimelineLabel(timeline);
        var items = streams.map(function (stream) {
            var subtitle = stream.voiceLabel + ' — ' + stream.title;
            if (statusLabel) {
                subtitle = subtitle + ' • ' + statusLabel;
            }
            return {
                title: stream.source + ' • ' + stream.quality,
                subtitle: subtitle,
                stream: stream
            };
        });

        var slowLabel = formatSlowSourcesLabel(slowSources);
        if (allowSlowSearch && slowLabel) {
            items.push({
                title: 'Дошукати на ' + slowLabel,
                subtitle: 'Повільний пошук — може зайняти 10–30 с',
                isSlowSearch: true
            });
        }

        var selectTitle = 'Вибір потоку (UA)';
        if (isSeries) {
            selectTitle = 'S' + padTwoDigits(season) + 'E' + padTwoDigits(episode) + ' — Вибір потоку (UA)';
        }

        Lampa.Select.show({
            title: selectTitle,
            items: items,
            onSelect: function (selected) {
                if (selected.isSlowSearch) {
                    fetchSlowStreams(baseUrl, movie, isSeries, season, episode, title, fullQuery, streams, slowSources);
                    return;
                }
                playSelectedStream(movie, isSeries, season, episode, selected.stream, title);
            },
            onBack: function () {
                if (isSeries) {
                    openEpisodePicker(movie, season);
                } else {
                    Lampa.Controller.toggle('full_start');
                }
            }
        });
    }

    function fetchSlowStreams(baseUrl, movie, isSeries, season, episode, title, fullQuery, existingStreams, slowSources) {
        var slowLabel = formatSlowSourcesLabel(slowSources);
        Lampa.Noty.show('Пошук на ' + slowLabel + '...');

        fetch(baseUrl + '/api/search' + fullQuery + '&mode=slow')
            .then(function (response) {
                if (!response.ok) {
                    throw new Error('HTTP ' + response.status);
                }
                return response.json();
            })
            .then(function (data) {
                var incoming = data.streams || [];
                var newStreams = buildUniqueNewStreams(existingStreams, incoming);
                if (newStreams.length > 0) {
                    Lampa.Noty.show('Знайдено ще ' + String(newStreams.length) + ' на ' + slowLabel);
                    var merged = newStreams.concat(existingStreams);
                    showStreamsSelect(baseUrl, movie, isSeries, season, episode, title, fullQuery, merged, slowSources, false);
                    return;
                }

                if (existingStreams.length > 0) {
                    Lampa.Noty.show('На ' + slowLabel + ' додаткових потоків не знайдено');
                    showStreamsSelect(baseUrl, movie, isSeries, season, episode, title, fullQuery, existingStreams, slowSources, false);
                    return;
                }

                Lampa.Noty.show('Українських потоків не знайдено');
            })
            .catch(function () {
                if (existingStreams.length > 0) {
                    Lampa.Noty.show('Помилка пошуку на ' + slowLabel);
                    showStreamsSelect(baseUrl, movie, isSeries, season, episode, title, fullQuery, existingStreams, slowSources, true);
                    return;
                }
                Lampa.Noty.show('Помилка підключення до ' + baseUrl);
            });
    }

    function sendBackendSearch(baseUrl, movie, isSeries, season, episode, title, query) {
        fetch(baseUrl + '/api/search' + query + '&mode=fast')
            .then(function (response) {
                if (!response.ok) {
                    throw new Error('HTTP ' + response.status);
                }
                return response.json();
            })
            .then(function (data) {
                var streams = data.streams || [];
                var slowSources = [];
                if (Array.isArray(data.slowSources)) {
                    slowSources = data.slowSources;
                }

                if (streams.length === 0) {
                    var slowLabel = formatSlowSourcesLabel(slowSources);
                    if (slowLabel) {
                        Lampa.Noty.show('Швидкі сайти порожні. Пошук на ' + slowLabel + '...');
                        fetchSlowStreams(baseUrl, movie, isSeries, season, episode, title, query, [], slowSources);
                        return;
                    }
                    Lampa.Noty.show('Українських потоків не знайдено');
                    return;
                }

                var allowSlowSearch = slowSources.length > 0;
                showStreamsSelect(baseUrl, movie, isSeries, season, episode, title, query, streams, slowSources, allowSlowSearch);
            })
            .catch(function () {
                Lampa.Noty.show('Помилка підключення до ' + baseUrl);
            });
    }

    function fetchStreams(movie, season, episode) {
        var baseUrl = getBackendUrl();
        if (!baseUrl) {
            Lampa.Noty.show('Вкажіть адресу бекенду в Налаштування → UA Lampa');
            return;
        }

        var isSeries = isSeriesCard(movie);
        var type = 'movie';
        if (isSeries) {
            type = 'tv';
        }

        var title = movie.title || movie.name || '';
        var original = movie.original_title || movie.original_name || '';
        var dateValue = movie.release_date || movie.first_air_date || '';
        var year = '';
        if (dateValue.length >= 4) {
            year = dateValue.slice(0, 4);
        }

        var query = '?title=' + encodeURIComponent(title) +
            '&original=' + encodeURIComponent(original) +
            '&year=' + encodeURIComponent(year) +
            '&type=' + encodeURIComponent(type) +
            '&season=' + encodeURIComponent(season) +
            '&episode=' + encodeURIComponent(episode) +
            '&tmdbId=' + encodeURIComponent(movie.id || '');

        Lampa.Noty.show('Пошук українських потоків...');

        fetchAlternativeTitles(movie, type, title, original, function (altTitles) {
            var fullQuery = query;
            if (altTitles.length > 0) {
                fullQuery = query + '&alt=' + encodeURIComponent(altTitles.join('|'));
            }
            sendBackendSearch(baseUrl, movie, isSeries, season, episode, title, fullQuery);
        });
    }

    function openEpisodePicker(movie, seasonNumber) {
        var episodeCount = getSeasonEpisodeCount(movie, seasonNumber);
        var lastWatched = getLastWatched(movie);
        var episodeItems = [];

        for (var ep = 1; ep <= episodeCount; ep++) {
            var timeline = getTimelineView(movie, true, seasonNumber, ep);
            var statusLabel = formatTimelineLabel(timeline);
            var isLastEpisode = false;
            if (lastWatched && Number(lastWatched.season) === Number(seasonNumber) && Number(lastWatched.episode) === ep) {
                isLastEpisode = true;
            }

            var subtitleParts = [];
            if (statusLabel) {
                subtitleParts.push(statusLabel);
            }
            if (isLastEpisode) {
                subtitleParts.push('Остання');
            }

            var item = {
                title: 'Серія ' + String(ep),
                episode: ep,
                selected: isLastEpisode
            };
            if (subtitleParts.length > 0) {
                item.subtitle = subtitleParts.join(' • ');
            }

            episodeItems.push(item);
        }

        Lampa.Select.show({
            title: 'Сезон ' + String(seasonNumber) + ' — Серія',
            items: episodeItems,
            onSelect: function (chosenEpisode) {
                fetchStreams(movie, seasonNumber, chosenEpisode.episode);
            },
            onBack: function () {
                openSeriesPicker(movie);
            }
        });
    }

    function openSeriesPicker(movie) {
        var maxSeasons = getSeasonCount(movie);
        var lastWatched = getLastWatched(movie);
        var seasonItems = [];

        for (var s = 1; s <= maxSeasons; s++) {
            var isLastSeason = false;
            if (lastWatched && Number(lastWatched.season) === s) {
                isLastSeason = true;
            }

            seasonItems.push({
                title: 'Сезон ' + String(s),
                subtitle: buildSeasonSubtitle(movie, s, lastWatched),
                season: s,
                selected: isLastSeason
            });
        }

        Lampa.Select.show({
            title: 'Сезон',
            items: seasonItems,
            onSelect: function (chosenSeason) {
                openEpisodePicker(movie, chosenSeason.season);
            },
            onBack: function () {
                Lampa.Controller.toggle('full_start');
            }
        });
    }

    function addCardButton(event) {
        var root = event.object.activity.render();
        if (root.find('.view--ualampa').length) {
            return;
        }

        var movie = event.data.movie;
        var button = $(
            '<div class="full-start__button selector view--ualampa">' +
            '<svg viewBox="0 0 24 24" fill="currentColor" style="width:1.4em;height:1.4em;"><path d="M8 5v14l11-7z"/></svg>' +
            '<span>UA Онлайн</span>' +
            '</div>'
        );

        button.on('hover:enter', function () {
            if (isSeriesCard(movie)) {
                openSeriesPicker(movie);
            } else {
                fetchStreams(movie, 1, 1);
            }
        });

        var anchor = root.find('.view--torrent');
        if (anchor.length) {
            anchor.after(button);
        } else {
            root.find('.full-start__buttons').append(button);
        }
    }

    function startPlugin() {
        registerSettings();
        Lampa.Listener.follow('full', function (event) {
            if (event.type === 'complite') {
                addCardButton(event);
            }
        });
    }

    if (window.appready) {
        startPlugin();
    } else {
        Lampa.Listener.follow('app', function (event) {
            if (event.type === 'ready') {
                startPlugin();
            }
        });
    }
})();