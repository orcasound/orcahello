using AIForOrcas.Client.BL.Services;
using AIForOrcas.Client.Web.Models;
using AIForOrcas.DTO;
using AIForOrcas.DTO.API;
using Blazored.Toast.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace AIForOrcas.Client.Web.Pages.Detections
{
    public abstract class PaginatedDetectionsPageBase<TFilter> : ComponentBase, IDisposable
        where TFilter : IFilterOptions, new()
    {
        [Inject]
        protected IJSRuntime JSRuntime { get; set; }

        [Inject]
        protected IDetectionService Service { get; set; }

        [Inject]
        protected IToastService ToastService { get; set; }

        [Inject]
        protected UserTagCache TagCache { get; set; }

        [Inject]
        protected AuthenticationStateProvider AuthenticationStateProvider { get; set; }

        protected string _userId;
        protected List<Detection> detections = null;
        protected List<DetectionMinute> detectionMinutes = null;

        protected PaginationOptionsDTO paginationOptions = new PaginationOptionsDTO() { RecordsPerPage = 0, MinutesPerPage = 5, Page = 1 };

        protected TFilter filterOptions = new TFilter();

        protected PaginationResultsDTO pagination = new PaginationResultsDTO();

        protected string loadStatus = null;
        protected long LoadVersion { get; private set; }
        protected bool IsDisposed { get; private set; }

        // Set after a submit; consumed once the re-rendered list is in the DOM.
        protected string _scrollToDetectionId;

        protected override async Task OnInitializedAsync()
        {
            await LoadDetections();

            var authState = await AuthenticationStateProvider.GetAuthenticationStateAsync();
            var user = authState.User;
            _userId = user.FindFirst("oid")?.Value;
        }

        /// <summary>
        /// Load the latest selection. A newer page or filter can supersede either fetch.
        /// </summary>
        /// <returns>True if this load supplied the current page state.</returns>
        protected virtual async Task<bool> LoadDetections()
        {
            if (IsDisposed)
            {
                return false;
            }

            var version = ++LoadVersion;
            _scrollToDetectionId = null;
            loadStatus = "Loading records...";
            detections = null;

            var paginatedResponse = await FetchDetectionsAsync(paginationOptions, filterOptions);

            if (version != LoadVersion)
            {
                return false;
            }

            // The requested page may have disappeared. Fetch the last page before publishing counts.
            if (paginatedResponse.TotalAmountPages > 0 && paginationOptions.Page > paginatedResponse.TotalAmountPages)
            {
                paginationOptions.Page = paginatedResponse.TotalAmountPages;
                paginatedResponse = await FetchDetectionsAsync(paginationOptions, filterOptions);
                if (version != LoadVersion)
                {
                    return false;
                }
            }

            pagination.TotalNumberOfRecords = paginatedResponse.TotalNumberRecords;
            pagination.TotalNumberOfMinutes = paginatedResponse.TotalNumberMinutes;
            pagination.TotalNumberOfPages = paginatedResponse.TotalAmountPages;
            pagination.CurrentPage = paginationOptions.Page;

            if (paginatedResponse.Response == null)
            {
                loadStatus = "An unknown error occurred while loading records...";
            }
            else if (paginatedResponse.Response.Count == 0)
            {
                // Default empty message; pages can override by overriding SetEmptyLoadStatus
                SetEmptyLoadStatus(paginatedResponse);
            }
            else
            {
                loadStatus = null;
                detections = paginatedResponse.Response;
            }

            detectionMinutes = DetectionMinute.CreateDetectionMinutes(detections);
            return true;
        }

        protected virtual void SetEmptyLoadStatus(PaginatedResponseDTO<List<Detection>> paginatedResponse)
        {
            loadStatus = "No records found for the selected filter options. Please select a different set of filter options...";
        }

        protected abstract Task<PaginatedResponseDTO<List<Detection>>> FetchDetectionsAsync(PaginationOptionsDTO paginationOptions, TFilter filterOptions);

        protected virtual Task ActOnSelectPageCallback(PaginationOptionsDTO returnedPaginationOptions)
        {
            paginationOptions = returnedPaginationOptions;
            return LoadSelectionAsync();
        }

        protected virtual Task ActOnApplyFilterCallback(TFilter returnedFilterOptions)
        {
            filterOptions = returnedFilterOptions;
            paginationOptions.Page = 1;
            return LoadSelectionAsync();
        }

        // Stop the previous player at selection time, even if a submit supersedes this load.
        // Start both operations before yielding. The EventCallback renders when they finish.
        private Task LoadSelectionAsync()
        {
            return Task.WhenAll(LoadDetections(), JSRuntime.InvokeVoidAsync("DestroyActivePlayer").AsTask());
        }

        protected virtual async Task ActOnSubmitCallback(DetectionUpdate request)
        {
            await Service.UpdateRequestAsync(request);

            List<string> leafTags = Detection.GetLeafTags(request.Tags);
            TagCache.SetTags(_userId, leafTags);

            await LoadDetections();
        }

        protected override async Task OnAfterRenderAsync(bool firstRender)
        {
            if (_scrollToDetectionId != null)
            {
                string detectionId = _scrollToDetectionId;
                _scrollToDetectionId = null;
                await JSRuntime.InvokeVoidAsync("ScrollCardIntoView", detectionId);
            }

            await base.OnAfterRenderAsync(firstRender);
        }

        public void Dispose()
        {
            IsDisposed = true;
            ++LoadVersion;
            _scrollToDetectionId = null;
            JSRuntime.InvokeVoidAsync("DestroyActivePlayer");
        }
    }
}
