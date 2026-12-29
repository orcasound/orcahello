# Moderator Front End System

This directory contains two separate moderator front end system implementations:

* AIForOrcas: this implementation is what is currently deployed at https://aifororcas.azurewebsites.net/ and https://aifororcasdetections.azurewebsites.net/swagger/index.html
* OrcaHello: this implementation is intended as the future replacement and is now deployed at https://aifororcasdetections2.azurewebsites.net/swagger/index.html

## AI For Orcas - Moderator Front End System

The moderator front end is responsible for presenting the candidate whale calls to the designated moderators so they can confirm the calls as legitimate or as false positives.

The basic workflow is as follows:
- The notification system sends designated moderators an email indicating there are one or more candidates to review.
- The moderator logs into the moderator front end and is presented with the list of candidate calls including a spectrogram image of the call.
- The moderator then listens to these calls and indicates whether it is a confirmed call, a false positive, or an undetermined call; they can also add sortable tags and provide comments.
- If the call is confirmed, notifications are sent out to the designated subscribers informing them of the presence of whales in the designated area.

### Returning to the candidate list

When Details or Map opens over the list, use the browser's Back button to close it without losing your place. Forward reopens the dialog until you leave the list or its card is replaced. Ctrl-click or Command-click Details to open the detection in a separate tab.

To check this behavior, filter the list and scroll to a card below the first screen.

1. Open Details and start playback. Press Back. Check that playback stops, the dialog closes and the same card and filters are still in view.
2. Press Forward, then Escape. Repeat with Map. Try Back while the dialog is still opening.
3. Close a dialog with OK, then press Back. It should navigate to the previous page without an extra press.
4. From the dashboard, go to the list and open Details. Use the browser history menu to jump straight back to the dashboard. Check that it responds to clicks and scrolling.
5. Open Details, press Back, open Show Links and press Forward. Only Details should remain open. Press Back and check that the list scrolls again.
6. Close Details and immediately open Map. Check that Map stays open, that the list does not scroll behind it and that Back closes it without leaving the list.
7. From the dashboard, go to the list, open Details and press Back. Change the page or filter so the card is gone, then press Forward. No dialog should open. Open and close Details on another card, then press Back once. It should return to the dashboard. Repeat with a submitted card instead of a filter, and by going back to the dashboard and forward twice.
8. Open Details and, before it appears, use the browser history menu to jump to the dashboard. Details should not appear over the dashboard, and the console should show no errors.
9. Open Details and press Back. Open Show Links and, while it is still opening, press Forward and then Back. Show Links should stay open.
10. Open Details, then enter another site's address in the same tab. Press Back. If the list reloads, no dialog should be open and one more Back should return to the page before the list. Check that Forward can still reach the other site. In a tab with a very long history (about 50 pages), Forward may return to the list instead. Use the browser history menu to reach the later page.
11. On a slow connection, submit a card and open its Details before the list reloads. Repeat with Details on a later card. When the list reloads, Details should close by itself, its audio should stop and the next card should stay in view. Open Details on the next card and check that its ID, spectrogram and audio match.
12. From another site, go to the list and open Details. Return to the other site, then use the browser history menu to jump straight to the last list entry. If the list reloads, no dialog should be open. Press Forward. The list should stay in view, and one Back should return to the other site.

## Architecture
The moderator front end solution has two primary components that are both located in the /ModeratorFrontEnd/AIForOrcas folder:

### A Web API to Interact with the CosmosDB backend
This is a standard .NET Core Web API found in the AIForOrcas.Server project and is published to Azure App Service as https://aifororcasdetections.azurewebsites.net/swagger

#### Publish Settings
- Site Url: https://aifororcasdetections.azurewebsites.net/swagger
- Resource group: AIForOrcas
- Configuration: Release
- Target framework: net6.0
- Deployment mode: Self-contained
- Target runtime: win-x86

### A Web Fontend
This is a .NET Core Blazor-based web site found in the AIForOrcas.Client.Web project and is published to Azure App Service as https://aifororcas.azurewebsites.net

#### Publish Settings
- Site Url: https://aifororcas.azurewebsites.net
- Resource group: AIForOrcas
- Configuration: Release
- Target framework: net10.0
- Deployment mode: Framework-dependent
- Build target: win-x86 (the workflow's publish command does not specify a runtime)

### Deployment
The AIForOrcas.Server and AIForOrcas.Client.Web projects are built and deployed using GitHub Actions workflows:
* [AIForOrcas.Server.yaml](/.github/workflows/AIForOrcas.Server.yaml)
* [AIForOrcas.Client.Web.yaml](/.github/workflows/AIForOrcas.Client.Web.yaml)

### Additional Projects
The remaining projects in the solution represent code that is shared between the two projects (i.e., DTOs/Models, Business Logic, etc.)

## Release Notes

### 2022-09-21
#### AIForOrcas.Server
**Overall**
- Migrated target framework to .NET 6
- Updated NuGet packages to .NET 6 versions
- Dropped the namespace {} for all classes (a new .NET 6 feature)
- Migrated Program.cs and Startup.cs to hosting in Program.cs (a new .NET 6 feature)
- Moved service injections and configurations into their own extension classes to shorten and cleanup Program.cs
- Added Azure Active Directory authentication

**Swagger**
- Set up authentication for the Swagger documentation so protected endpoints could be accessed
- Cleaned up the Swagger documentation for all the controllers
- Finished descriptions for the classes used in the Swagger documentation
- Removed the Schema list from the bottom the Swagger page

**DetectionsController**
- Set up policy-based authentication for PUT endpoint

**TagsController**
- Set up policy-based authentication for PUT and DELETE endpoints

#### AIForOrcas.Client.Web
**Overall**
- Migrated to .NET 6
- NuGet packages updated to .NET 6 versions
- Migrated Program.cs and Startup.cs to hosting in Program.cs (a new .NET 6 feature)
- Created a global usings file and moved all the using reference into it (a new .NET 6 feature)
- Dropped the namespace {} for all classes (a new .NET 6 feature)
- Set up authentication against the API
- Removed uneeded Azure B2C components
- Moved Configuration settings into their own class and injected into various classes for use
- Moved service injections and configurations into their own extension classes to shorten and cleanup Program.cs

**Detections**
- Tweaked style on Submit button to match spacing with other buttons
- Changed the component so that modifyable content is only available when a user is logged in as a moderator
- Changed the component so that the Submit button is only available when a user is logged in as a moderator

**Confirmed, False Positive, Unknown Detections**
- Changed the pages so that a detection's information (Tags, Comments, Results) can be updated after the initial moderator has reviewed

**Dashboard/User Activity**
- Changed so that clicking a detection link associated with a Tag opens it in a new tab so that
  users don't have to reload the tag list when they close the detection link

### 2021-03-15
#### AIForOrcas.Server
**DetectionsController**
- Added filter by hydrophone location to the GetAsync, GetUnreviewedAsync, GetConfirmedAsync, GetFalsePositivesAsync, and GetUnknownsAsync endpoints
- Added 3-hour and 6-hour options to the timeframe filter for the GetAsync, GetUnreviewedAsync, GetConfirmedAsync, GetFalsePositivesAsync, and GetUnknownsAsync endpoints

**MetricsController**
- Fixed bug related to capitalization differences and sorting problems in hand-entered Tags for GetSystemMetrics and GetModeratorMetrics endpoints

#### AIForOrcas.Client.BL
**DateHelper**
- Fixed bug that was causing DST dates to incorrectly convert

#### AIForOrcas.Client.Web
**CandidateFilterComponent (used by Candidates and Unknowns pages)**
- Added hydrophone location filter
- Added 3 hour and 6 hour options to the timespan filter

**ReviewedFilterComponent (used by Confirmed and False Positives pages)**
- Added hydrophone location filter
- Added 3 hour and 6 hour options to the timespan filter in the ReviewedFilterComponent 

**DetectionComponent**
- Fixed bug that kept the .WAV file playing even after the Spectrogram/Details modal is closed
- Fixed bug that was allowing drag and drop action on the Spectrogram/Details modal to incorrectly draw new regions
- Fixed bug that was allowing regions on the Spectrogram/Details modal to be resized

**Candidates page**
- Set the default timespan option to 6 hours 

## Archive
There are two additional folders in ModeratorFrontEnd folder and represent prototype/POC code. They should NOT be built, published or deployed to Azure as they will not work with the currently deployed CosmosDB instance.
