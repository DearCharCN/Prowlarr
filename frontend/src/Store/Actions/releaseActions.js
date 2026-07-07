import $ from 'jquery';
import React from 'react';
import { createAction } from 'redux-actions';
import { batchActions } from 'redux-batched-actions';
import Icon from 'Components/Icon';
import { filterBuilderTypes, filterBuilderValueTypes, filterTypePredicates, icons, sortDirections } from 'Helpers/Props';
import { createThunk, handleThunks } from 'Store/thunks';
import createAjaxRequest from 'Utilities/createAjaxRequest';
import getSectionState from 'Utilities/State/getSectionState';
import updateSectionState from 'Utilities/State/updateSectionState';
import translate from 'Utilities/String/translate';
import { set, update, updateItem } from './baseActions';
import createHandleActions from './Creators/createHandleActions';
import createSetClientSideCollectionFilterReducer from './Creators/Reducers/createSetClientSideCollectionFilterReducer';
import createSetTableOptionReducer from './Creators/Reducers/createSetTableOptionReducer';

//
// Variables

export const section = 'releases';

let abortCurrentRequest = null;
let mediaInfoAbortRequests = [];
let mediaInfoSearchId = 0;

const mediaInfoConcurrency = 1;
const mediaInfoRetryDelay = 15000;
const mediaInfoMaxRetries = 3;
const mediaInfoSortKeys = ['languages', 'subs'];

//
// State

export const defaultState = {
  isFetching: false,
  isPopulated: false,
  isGrabbing: false,
  isMediaInfoFetching: false,
  isMediaInfoComplete: false,
  mediaInfoTotal: 0,
  mediaInfoCompleted: 0,
  error: null,
  grabError: null,
  items: [],
  sortKey: 'age',
  sortDirection: sortDirections.ASCENDING,
  secondarySortKey: 'sortTitle',
  secondarySortDirection: sortDirections.ASCENDING,

  defaults: {
    searchType: 'search',
    searchQuery: '',
    searchIndexerIds: [],
    searchCategories: [],
    searchLimit: 100,
    searchOffset: 0
  },

  columns: [
    {
      name: 'select',
      columnLabel: 'Select',
      isSortable: false,
      isVisible: true,
      isModifiable: false,
      isHidden: true
    },
    {
      name: 'protocol',
      label: () => translate('Protocol'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'age',
      label: () => translate('Age'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'sortTitle',
      label: () => translate('Title'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'indexer',
      label: () => translate('Indexer'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'size',
      label: () => translate('Size'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'files',
      label: () => translate('Files'),
      isSortable: true,
      isVisible: false
    },
    {
      name: 'grabs',
      label: () => translate('Grabs'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'peers',
      label: () => translate('Peers'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'category',
      label: () => translate('Category'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'languages',
      label: () => translate('Audio'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'subs',
      label: () => translate('Subtitles'),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'indexerFlags',
      columnLabel: () => translate('IndexerFlags'),
      label: React.createElement(Icon, {
        name: icons.FLAG,
        title: () => translate('IndexerFlags')
      }),
      isSortable: true,
      isVisible: true
    },
    {
      name: 'actions',
      columnLabel: () => translate('Actions'),
      isVisible: true,
      isModifiable: false
    }
  ],

  sortPredicates: {
    age: function(item) {
      return item.ageMinutes;
    },

    peers: function(item) {
      const seeders = item.seeders || 0;
      const leechers = item.leechers || 0;

      return seeders * 1000000 + leechers;
    },

    indexerFlags: function(item) {
      const indexerFlags = item.indexerFlags;
      const releaseWeight = item.releaseWeight;

      if (indexerFlags.length === 0) {
        return releaseWeight + 1000000;
      }

      return releaseWeight;
    },

    category: function(item) {
      if (item.categories !== undefined && item.categories.length > 0) {
        const sortedCats = item.categories.filter((cat) => cat.name !== undefined).sort((c) => c.id);
        const firstCat = sortedCats[0];

        return firstCat.name;
      }
    },

    languages: function(item, sortDirection) {
      return getMediaInfoSortValue(item, 'languages', sortDirection);
    },

    subs: function(item, sortDirection) {
      return getMediaInfoSortValue(item, 'subs', sortDirection);
    }
  },

  filters: [
    {
      key: 'all',
      label: () => translate('All'),
      filters: []
    }
  ],

  filterPredicates: {
    languages: function(item, filterValue, type) {
      const predicate = filterTypePredicates[type];

      return predicate(getAudioSummary(item), filterValue);
    },

    subs: function(item, filterValue, type) {
      const predicate = filterTypePredicates[type];

      return predicate(getListSummary(item.subs), filterValue);
    },

    mediaInfoStatus: function(item, filterValue, type) {
      const predicate = filterTypePredicates[type];

      return predicate(getMediaInfoStatusSummary(item), filterValue);
    },

    peers: function(item, filterValue, type) {
      const predicate = filterTypePredicates[type];

      const seeders = item.seeders || 0;
      const leechers = item.leechers || 0;
      const peers = seeders + leechers;

      return predicate(peers, filterValue);
    }
  },

  filterBuilderProps: [
    {
      name: 'title',
      label: () => translate('Title'),
      type: filterBuilderTypes.STRING
    },
    {
      name: 'age',
      label: () => translate('Age'),
      type: filterBuilderTypes.NUMBER
    },
    {
      name: 'protocol',
      label: () => translate('Protocol'),
      type: filterBuilderTypes.EXACT,
      valueType: filterBuilderValueTypes.PROTOCOL
    },
    {
      name: 'indexerId',
      label: () => translate('Indexer'),
      type: filterBuilderTypes.EXACT,
      valueType: filterBuilderValueTypes.INDEXER
    },
    {
      name: 'size',
      label: () => translate('Size'),
      type: filterBuilderTypes.NUMBER,
      valueType: filterBuilderValueTypes.BYTES
    },
    {
      name: 'files',
      label: () => translate('Files'),
      type: filterBuilderTypes.NUMBER
    },
    {
      name: 'grabs',
      label: () => translate('Grabs'),
      type: filterBuilderTypes.NUMBER
    },
    {
      name: 'seeders',
      label: () => translate('Seeders'),
      type: filterBuilderTypes.NUMBER
    },
    {
      name: 'peers',
      label: () => translate('Peers'),
      type: filterBuilderTypes.NUMBER
    },
    {
      name: 'languages',
      label: () => translate('Audio'),
      type: filterBuilderTypes.STRING
    },
    {
      name: 'subs',
      label: () => translate('Subtitles'),
      type: filterBuilderTypes.STRING
    },
    {
      name: 'mediaInfoStatus',
      label: () => translate('AdditionalData'),
      type: filterBuilderTypes.STRING
    }
  ],
  selectedFilterKey: 'all'

};

export const persistState = [
  'releases.sortKey',
  'releases.sortDirection',
  'releases.customFilters',
  'releases.selectedFilterKey',
  'releases.columns'
];

//
// Actions Types

export const FETCH_RELEASES = 'releases/fetchReleases';
export const CANCEL_FETCH_RELEASES = 'releases/cancelFetchReleases';
export const SET_RELEASES_SORT = 'releases/setReleasesSort';
export const CLEAR_RELEASES = 'releases/clearReleases';
export const GRAB_RELEASE = 'releases/grabRelease';
export const SAVE_RELEASE = 'releases/saveRelease';
export const BULK_GRAB_RELEASES = 'release/bulkGrabReleases';
export const UPDATE_RELEASE = 'releases/updateRelease';
export const SET_RELEASES_FILTER = 'releases/setReleasesFilter';
export const SET_RELEASES_TABLE_OPTION = 'releases/setReleasesTableOption';
export const SET_SEARCH_DEFAULT = 'releases/setSearchDefault';

//
// Action Creators

export const fetchReleases = createThunk(FETCH_RELEASES);
export const cancelFetchReleases = createThunk(CANCEL_FETCH_RELEASES);
export const setReleasesSort = createAction(SET_RELEASES_SORT);
export const clearReleases = createAction(CLEAR_RELEASES);
export const grabRelease = createThunk(GRAB_RELEASE);
export const saveRelease = createThunk(SAVE_RELEASE);
export const bulkGrabReleases = createThunk(BULK_GRAB_RELEASES);
export const updateRelease = createAction(UPDATE_RELEASE);
export const setReleasesFilter = createAction(SET_RELEASES_FILTER);
export const setReleasesTableOption = createAction(SET_RELEASES_TABLE_OPTION);
export const setSearchDefault = createAction(SET_SEARCH_DEFAULT);

//
// Helpers

function getListSummary(values = []) {
  return values.filter(Boolean).join(', ');
}

function getAudioSummary(item) {
  const {
    languages = [],
    audioInfo = []
  } = item;

  if (audioInfo.length) {
    return audioInfo
      .map(({ language, specification }) => {
        if (language && specification) {
          return `${language}: ${specification}`;
        }

        return language || specification;
      })
      .filter(Boolean)
      .join('; ');
  }

  return getListSummary(languages);
}

function getMediaInfoStatusSummary(item) {
  if (item.mediaInfoStatus) {
    return item.mediaInfoStatus;
  }

  if (item.mediaInfoProgressStatus) {
    return item.mediaInfoProgressStatus;
  }

  return '';
}

function isMediaInfoSortKey(sortKey) {
  return mediaInfoSortKeys.includes(sortKey);
}

function getMediaInfoSummary(item, sortKey) {
  if (sortKey === 'languages') {
    return getAudioSummary(item);
  }

  return getListSummary(item.subs);
}

function getMediaInfoSortValue(item, sortKey, sortDirection) {
  const sortValue = item.mediaInfoSortValues?.[sortKey];
  const normalized = sortValue?.trim().toLocaleLowerCase();
  const hasValueGroup = sortDirection === sortDirections.DESCENDING ? '1' : '0';
  const emptyGroup = sortDirection === sortDirections.DESCENDING ? '0' : '1';

  if (!normalized) {
    return `${emptyGroup}|`;
  }

  return `${hasValueGroup}|${normalized}`;
}

function snapshotMediaInfoSortValues(items, sortKey) {
  return items.map((item) => {
    return {
      ...item,
      mediaInfoSortValues: {
        ...item.mediaInfoSortValues,
        [sortKey]: getMediaInfoSummary(item, sortKey)
      }
    };
  });
}

function getMediaInfoProgress(releases = []) {
  const progressRelease = releases.reduce((best, release) => {
    if (!release.mediaInfoProgressStatus) {
      return best;
    }

    if (!best) {
      return release;
    }

    const completed = release.mediaInfoProgressCompleted || 0;
    const bestCompleted = best.mediaInfoProgressCompleted || 0;
    const total = release.mediaInfoProgressTotal || 0;
    const bestTotal = best.mediaInfoProgressTotal || 0;

    if (completed !== bestCompleted) {
      return completed > bestCompleted ? release : best;
    }

    return total >= bestTotal ? release : best;
  }, null);

  if (progressRelease) {
    const total = progressRelease.mediaInfoProgressTotal || 0;
    const completed = progressRelease.mediaInfoProgressCompleted || 0;

    return {
      isMediaInfoFetching: progressRelease.mediaInfoProgressStatus === 'pending',
      isMediaInfoComplete: progressRelease.mediaInfoProgressStatus === 'completed',
      mediaInfoTotal: total,
      mediaInfoCompleted: completed
    };
  }

  const pendingCount = releases.filter((release) => {
    return release.mediaInfoStatus === 'pending';
  }).length;

  return {
    isMediaInfoFetching: pendingCount > 0,
    isMediaInfoComplete: pendingCount === 0,
    mediaInfoTotal: pendingCount,
    mediaInfoCompleted: 0
  };
}

function mergeReleaseMediaInfo(releases, payload) {
  const index = releases.findIndex((release) => {
    return release.guid === payload.guid;
  });

  if (index < 0) {
    return releases;
  }

  const updatedRelease = {
    ...releases[index],
    ...payload
  };
  const updatedReleases = [...releases];
  updatedReleases.splice(index, 1, updatedRelease);

  return updatedReleases;
}

function normalizeMediaInfoColumns(state) {
  const releaseState = getSectionState(state, section);
  const normalizedColumns = releaseState.columns.map((column) => {
    if (column.name === 'languages' || column.name === 'subs') {
      return {
        ...column,
        isSortable: true
      };
    }

    return column;
  });

  return {
    columns: normalizedColumns
  };
}

function abortMediaInfoRequests() {
  mediaInfoSearchId++;
  mediaInfoAbortRequests.forEach((abortRequest) => abortRequest());
  mediaInfoAbortRequests = [];
}

function removeMediaInfoAbortRequest(abortRequest) {
  mediaInfoAbortRequests = mediaInfoAbortRequests.filter((request) => {
    return request !== abortRequest;
  });
}

function fetchReleaseMediaInfo(releases, dispatch, getState) {
  const pendingReleases = releases.filter((release) => {
    return release.mediaInfoStatus === 'pending';
  });

  dispatch(set({
    section,
    ...getMediaInfoProgress(releases)
  }));

  if (!pendingReleases.length) {
    return;
  }

  const searchId = mediaInfoSearchId;
  const queue = [...pendingReleases];
  const retryCounts = {};
  let activeRequests = 0;

  function startNext() {
    if (searchId !== mediaInfoSearchId) {
      return;
    }

    while (activeRequests < mediaInfoConcurrency && queue.length) {
      const {
        guid,
        indexerId,
        mediaInfoSearchId: releaseMediaInfoSearchId
      } = queue.shift();

      activeRequests++;

      const {
        request,
        abortRequest
      } = createAjaxRequest({
        url: '/search/mediaInfo',
        method: 'POST',
        contentType: 'application/json',
        data: JSON.stringify({ guid, indexerId, mediaInfoSearchId: releaseMediaInfoSearchId })
      });

      mediaInfoAbortRequests.push(abortRequest);

      request.done((data) => {
        if (searchId === mediaInfoSearchId) {
          const releaseState = getSectionState(getState(), section);
          const updatedReleases = mergeReleaseMediaInfo(releaseState.items, data);

          dispatch(batchActions([
            update({ section, data: updatedReleases }),
            set({
              section,
              ...getMediaInfoProgress(updatedReleases)
            })
          ]));

          if (data.mediaInfoStatus === 'pending') {
            const retries = retryCounts[guid] || 0;

            if (retries < mediaInfoMaxRetries) {
              retryCounts[guid] = retries + 1;

              setTimeout(() => {
                if (searchId === mediaInfoSearchId) {
                  queue.push({ guid, indexerId, mediaInfoSearchId: releaseMediaInfoSearchId });
                  startNext();
                }
              }, mediaInfoRetryDelay);
            }
          }
        }
      });

      request.fail((xhr) => {
        if (searchId === mediaInfoSearchId && !xhr.aborted) {
          const releaseState = getSectionState(getState(), section);
          const updatedReleases = mergeReleaseMediaInfo(releaseState.items, {
            guid,
            mediaInfoStatus: 'failed'
          });

          dispatch(batchActions([
            update({ section, data: updatedReleases }),
            set({
              section,
              ...getMediaInfoProgress(updatedReleases)
            })
          ]));
        }
      });

      request.always(() => {
        activeRequests--;
        removeMediaInfoAbortRequest(abortRequest);

        startNext();
      });
    }
  }

  startNext();
}

//
// Action Handlers

export const actionHandlers = handleThunks({

  [FETCH_RELEASES]: function(getState, payload, dispatch) {
    abortMediaInfoRequests();

    dispatch(set({
      section,
      isFetching: true,
      isMediaInfoFetching: false,
      isMediaInfoComplete: false,
      mediaInfoTotal: 0,
      mediaInfoCompleted: 0,
      ...normalizeMediaInfoColumns(getState())
    }));

    const {
      id,
      ...otherPayload
    } = payload;

    const {
      request,
      abortRequest
    } = createAjaxRequest({
      url: id == null ? '/search' : `/search/${id}`,
      data: otherPayload,
      traditional: true
    });

    request.done((data) => {
      const releaseState = getSectionState(getState(), section);
      const releases = id == null && isMediaInfoSortKey(releaseState.sortKey) ?
        snapshotMediaInfoSortValues(data, releaseState.sortKey) :
        data;

      dispatch(batchActions([
        id == null ? update({ section, data: releases }) : updateItem({ section, ...releases }),

        set({
          section,
          isFetching: false,
          isPopulated: true,
          error: null
        })
      ]));

      if (id == null) {
        fetchReleaseMediaInfo(releases, dispatch, getState);
      }
    });

    request.fail((xhr) => {
      dispatch(set({
        section,
        isFetching: false,
        isPopulated: false,
        error: xhr.aborted ? null : xhr
      }));
    });

    abortCurrentRequest = function() {
      abortRequest();
      abortMediaInfoRequests();
    };
  },

  [CANCEL_FETCH_RELEASES]: function(getState, payload, dispatch) {
    if (abortCurrentRequest) {
      abortCurrentRequest = abortCurrentRequest();
    }
  },

  [GRAB_RELEASE]: function(getState, payload, dispatch) {
    const guid = payload.guid;

    dispatch(updateRelease({ guid, isGrabbing: true }));

    const promise = createAjaxRequest({
      url: '/search',
      method: 'POST',
      contentType: 'application/json',
      data: JSON.stringify(payload)
    }).request;

    promise.done((data) => {
      dispatch(updateRelease({
        guid,
        isGrabbing: false,
        isGrabbed: true,
        grabError: null
      }));
    });

    promise.fail((xhr) => {
      const grabError = xhr.responseJSON && xhr.responseJSON.message || 'Failed to add to download queue';

      dispatch(updateRelease({
        guid,
        isGrabbing: false,
        isGrabbed: false,
        grabError
      }));
    });
  },

  [SAVE_RELEASE]: function(getState, payload, dispatch) {
    const link = payload.downloadUrl;
    const file = payload.fileName;

    $.ajax({
      url: link,
      method: 'GET',
      headers: {
        'X-Prowlarr-Client': true
      },
      xhrFields: {
        responseType: 'blob'
      },
      success: function(data) {
        const a = document.createElement('a');
        const url = window.URL.createObjectURL(data);
        a.href = url;
        a.download = file;
        document.body.append(a);
        a.click();
        a.remove();
        window.URL.revokeObjectURL(url);
      }
    });
  },

  [BULK_GRAB_RELEASES]: function(getState, payload, dispatch) {
    dispatch(set({
      section,
      isGrabbing: true
    }));

    const promise = createAjaxRequest({
      url: '/search/bulk',
      method: 'POST',
      contentType: 'application/json',
      data: JSON.stringify(payload)
    }).request;

    promise.done((data) => {
      dispatch(batchActions([
        ...data.map(({ guid }) => {
          return updateRelease({
            guid,
            isGrabbing: false,
            isGrabbed: true,
            grabError: null
          });
        }),

        set({
          section,
          isGrabbing: false
        })
      ]));
    });

    promise.fail((xhr) => {
      dispatch(set({
        section,
        isGrabbing: false,
        grabError: xhr
      }));
    });
  }
});

//
// Reducers

export const reducers = createHandleActions({

  [CLEAR_RELEASES]: (state) => {
    const {
      sortKey,
      sortDirection,
      customFilters,
      selectedFilterKey,
      columns,
      ...otherDefaultState
    } = defaultState;

    return Object.assign({}, state, otherDefaultState);
  },

  [UPDATE_RELEASE]: (state, { payload }) => {
    const guid = payload.guid;
    const newState = Object.assign({}, state);
    const items = newState.items;
    const index = items.findIndex((item) => item.guid === guid);

    // Don't try to update if there isn't a matching item (the user closed the modal)
    if (index >= 0) {
      const item = Object.assign({}, items[index], payload);

      newState.items = [...items];
      newState.items.splice(index, 1, item);
    }

    return newState;
  },

  [SET_RELEASES_SORT]: (state, { payload }) => {
    const newState = getSectionState(state, section);

    const sortKey = payload.sortKey || newState.sortKey;
    let sortDirection = payload.sortDirection;

    if (!sortDirection) {
      if (payload.sortKey === newState.sortKey) {
        sortDirection = newState.sortDirection === sortDirections.ASCENDING ?
          sortDirections.DESCENDING :
          sortDirections.ASCENDING;
      } else {
        sortDirection = newState.sortDirection;
      }
    }

    newState.sortKey = sortKey;
    newState.sortDirection = sortDirection;

    if (isMediaInfoSortKey(sortKey)) {
      newState.items = snapshotMediaInfoSortValues(newState.items, sortKey);
    }

    return updateSectionState(state, section, newState);
  },

  [SET_SEARCH_DEFAULT]: function(state, { payload }) {
    const newState = getSectionState(state, section);

    newState.defaults = {
      ...newState.defaults,
      ...payload
    };

    return updateSectionState(state, section, newState);
  },

  [SET_RELEASES_FILTER]: createSetClientSideCollectionFilterReducer(section),

  [SET_RELEASES_TABLE_OPTION]: createSetTableOptionReducer(section)

}, defaultState, section);
