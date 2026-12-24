(function () {
    'use strict';

    var STORAGE_URL_KEY = 'ualampa_backend_url';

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

        var endpointType = 'movie';
        if (mediaType === 'tv') {
            endpointType = 'tv';
        }

        var url = Lampa.TMDB.api(endpointType + '/' + movie.id + '/alternative_titles?api_key=' + Lampa.TMDB.key());
        timerId = setTimeout(function () {
            finish([]);
        }, 3000);

        try {
            var network = new Lampa.Reguest();
            network.timeout(2500);
            network.silent(url, function (data) {
                finish(extractAlternativeTitles(data, primaryTitle, originalTitle));
            }, function () {
                finish([]);
            });
        } catch (err) {
            finish([]);
        }
    }

    function sendBackendSearch(baseUrl, title, query) {
        fetch(baseUrl + '/api/search' + query)
            .then(function (response) {
                if (!response.ok) {
                    throw new Error('HTTP ' + response.status);
                }
                return response.json();
            })
            .then(function (data) {
                var streams = data.streams || [];
                if (streams.length === 0) {
                    Lampa.Noty.show('Українських потоків не знайдено');
                    return;
                }

                var items = streams.map(function (stream) {
                    return {
                        title: stream.source + ' • ' + stream.quality,
                        subtitle: stream.voiceLabel + ' — ' + stream.title,
                        stream: stream
                    };
                });

                Lampa.Select.show({
                    title: 'Вибір потоку (UA)',
                    items: items,
                    onSelect: function (selected) {
                        Lampa.Player.play({
                            title: title + ' (' + selected.stream.source + ' ' + selected.stream.quality + ')',
                            url: selected.stream.url
                        });
                    },
                    onBack: function () {
                        Lampa.Controller.toggle('full_start');
                    }
                });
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

        var isSeries = Boolean(movie.first_air_date || movie.original_name);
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
            sendBackendSearch(baseUrl, title, fullQuery);
        });
    }

    function openSeriesPicker(movie) {
        var maxSeasons = movie.number_of_seasons || 10;
        var seasonItems = [];
        for (var s = 1; s <= maxSeasons; s++) {
            seasonItems.push({
                title: 'Сезон ' + s,
                season: s
            });
        }

        Lampa.Select.show({
            title: 'Сезон',
            items: seasonItems,
            onSelect: function (chosenSeason) {
                var episodeItems = [];
                for (var ep = 1; ep <= 30; ep++) {
                    episodeItems.push({
                        title: 'Серія ' + ep,
                        episode: ep
                    });
                }

                Lampa.Select.show({
                    title: 'Сезон ' + chosenSeason.season + ' — Серія',
                    items: episodeItems,
                    onSelect: function (chosenEpisode) {
                        fetchStreams(movie, chosenSeason.season, chosenEpisode.episode);
                    },
                    onBack: function () {
                        Lampa.Controller.toggle('full_start');
                    }
                });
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
            var isSeries = Boolean(movie.first_air_date || movie.original_name);
            if (isSeries) {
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