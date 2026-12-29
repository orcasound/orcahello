/* Candidate card layout on small landscape screens */

// Stacked at the card top (evidence first); once the details have scrolled into the
// top part of the screen the card body splits side by side, spectrogram pinned at
// half width beside the scrolling details. The distance the details move on a
// switch is compensated on the scroll position, so the content under the finger
// stays put. One passive scroll listener, one rAF-throttled pass over the cards.
var cardLayoutScheduled = false;
var cardLayoutWatching = false;
var landscapeSmallScreen = window.matchMedia('(orientation: landscape) and (min-width: 568px) and (max-width: 991.98px)');
// Of the viewport height, from the top. Two different lines so the layout can
// never flip back and forth at one scroll position: split when the details come
// up to 30%, stack again only once the row (the details' top edge in the split
// state) is back down past 45%.
var SPLIT_WHEN_DETAILS_WITHIN = 0.3;
var STACK_WHEN_DETAILS_BELOW = 0.45;

function UpdateCardLayout() {

	cardLayoutScheduled = false;

	var shift = 0;


	document.querySelectorAll('.detection-spectrogram').forEach(function (column) {
		var card = column.closest('.card');
		var row = column.parentElement;
		var details = row.querySelector('.detection-details');

		if (!card || !details) {
			return;
		}

		var split = card.classList.contains('detection-split');
		var wanted = split;

		if (!landscapeSmallScreen.matches) {
			wanted = false;
		} else if (!split && details.getBoundingClientRect().top <= window.innerHeight * SPLIT_WHEN_DETAILS_WITHIN) {
			wanted = true;
		} else if (split && row.getBoundingClientRect().top > window.innerHeight * STACK_WHEN_DETAILS_BELOW) {
			wanted = false;
		}

		if (wanted != split) {
			// Keep the content where the finger is: compensate the scroll by how far
			// the details column moved, not by the row height (the narrower column
			// also gets taller, so the two differ). A rotation or a resize switches
			// every card in one pass, so the shifts are summed and applied once at
			// the end; a card entirely below the fold moves nothing the moderator
			// can see and is left out of the sum.
			var before = details.getBoundingClientRect().top;
			card.classList.toggle('detection-split', wanted);
			var after = details.getBoundingClientRect().top;
			if (before < window.innerHeight) {
				shift += after - before;
			}
			ResizeActivePlayer();

			// Lets the css fade the full-width spectrogram back in
			window.clearTimeout(card.stackingTimer);
			card.classList.toggle('detection-stacking', !wanted);
			if (!wanted) {
				card.stackingTimer = window.setTimeout(function () { card.classList.remove('detection-stacking'); }, 700);
			}
		}
	});

	if (shift) {
		window.scrollBy(0, shift);
	}
}

// How much of the screen a pinned column is holding, so anything the browser scrolls
// to (a tab to the next field, an autofocus, a restored position) can clear it
// instead of landing underneath. The height only settles once the spectrogram image
// has loaded, so watch the element rather than measuring once.
var pinnedHeightObserver = null;

function WatchPinnedHeight() {

	var column = document.querySelector('.detection-spectrogram');
	if (!column || !window.ResizeObserver) {
		return;
	}

	var publish = function () {
		var height = getComputedStyle(column).position === 'sticky' ? Math.round(column.offsetHeight) : 0;
		document.documentElement.style.setProperty('--pinned-height', height + 'px');
	};

	if (pinnedHeightObserver) {
		pinnedHeightObserver.disconnect();
	}
	pinnedHeightObserver = new ResizeObserver(publish);
	pinnedHeightObserver.observe(column);
	publish();
}

function ScheduleCardLayout() {

	if (!cardLayoutScheduled) {
		cardLayoutScheduled = true;
		window.requestAnimationFrame(UpdateCardLayout);
	}
}

// Called after every card render; wires the listeners once and refreshes the state.
function WatchCardLayout() {

	if (!cardLayoutWatching) {
		cardLayoutWatching = true;
		window.addEventListener('scroll', ScheduleCardLayout, { passive: true });
		window.addEventListener('resize', ScheduleCardLayout);
		window.addEventListener('resize', WatchPinnedHeight);
	}

	WatchPinnedHeight();
	ScheduleCardLayout();
}

/* Sidebar Toggler */

// Below the md breakpoint the topbar hamburger is the way to open the sidebar, so
// it always starts collapsed there and the content gets the full width. On a larger
// screen the moderator's last choice is remembered instead.
var smallScreen = window.matchMedia('(max-width: 767.98px)');
var sidebarPreferenceKey = 'orcahello.sidebar-collapsed';

function ReadSideBarPreference() {
	try {
		return window.localStorage.getItem(sidebarPreferenceKey);
	} catch (e) {
		return null;   // private mode, or storage blocked
	}
}

function WriteSideBarPreference(collapsed) {
	try {
		window.localStorage.setItem(sidebarPreferenceKey, collapsed ? '1' : '0');
	} catch (e) {
		// nothing to do, the sidebar just will not remember
	}
}

// True when the sidebar should be collapsed for the viewport we are in now.
function SideBarShouldCollapse() {
	return smallScreen.matches || ReadSideBarPreference() === '1';
}

function ApplySideBarState(collapsed) {
	$("body").toggleClass("sidebar-toggled", collapsed);
	$(".sidebar").toggleClass("toggled", collapsed);
	if (collapsed) {
		$('.sidebar .collapse').collapse('hide');
	}
}

function CollapseSideBarOnSmallScreens() {

	ApplySideBarState(SideBarShouldCollapse());

	// Crossing the breakpoint re-decides: into the small range it collapses, back
	// out of it the remembered choice applies again.
	var onBreakpoint = function () {
		ApplySideBarState(SideBarShouldCollapse());
	};

	if (smallScreen.addEventListener) {
		smallScreen.addEventListener('change', onBreakpoint);
	} else {
		smallScreen.addListener(onBreakpoint);   // Safari before 14
	}

	// On a small screen the open sidebar covers the page, so a tap on a nav item
	// would navigate behind it. Close it on the way out. Only for links that leave
	// the page: the accordion togglers (href="#") and the external ones (target)
	// keep it open. Namespaced and re-bound so repeated renders leave one handler.
	$(document).off("click.sidebarnav").on("click.sidebarnav", ".sidebar a", function () {
		var href = $(this).attr("href");
		if (!smallScreen.matches || !href || href.charAt(0) === "#" || $(this).attr("target")) {
			return;
		}
		ApplySideBarState(true);
	});
}

// This script loads before Blazor renders, so the body class goes on now and the
// sidebar paints in its final state from the first frame (the css rule on
// body.sidebar-toggled .sidebar); CollapseSideBarOnSmallScreens then puts the
// sidebar's own class in step after the first render.
if (SideBarShouldCollapse()) {
	document.body.classList.add('sidebar-toggled');
}

function ToggleSideBar() {

	var collapsed = !$(".sidebar").hasClass("toggled");
	ApplySideBarState(collapsed);

	// The phone is always collapsed on arrival, so only a real screen records a
	// preference; otherwise a desktop choice would follow the moderator to the phone.
	if (!smallScreen.matches) {
		WriteSideBarPreference(collapsed);
	}

	ResizeActivePlayer();
}

/* Back to top */

// sb-admin drives this control with a queued fadeIn/fadeOut per scroll event, so a
// fast scroll on a phone leaves the queue running behind the finger and the control
// visible when it should not be (or the other way round). Decide it from the current
// scroll position on every frame instead; the css keys off the body class.
(function () {

	var pending = false;

	var update = function () {
		pending = false;
		var top = window.pageYOffset || document.documentElement.scrollTop || 0;
		document.body.classList.toggle('show-scroll-to-top', top > 100);
	};

	var onScroll = function () {
		if (!pending) {
			pending = true;
			window.requestAnimationFrame(update);
		}
	};

	window.addEventListener('scroll', onScroll, { passive: true });
	window.addEventListener('resize', onScroll, { passive: true });
	document.addEventListener('DOMContentLoaded', update);
	update();

	// sb-admin animates the jump with jQuery easing (easeInOutExpo), and that plugin
	// is not among the scripts this app loads, so its handler throws and the control
	// does nothing when tapped. Take the click first and scroll natively. Registered
	// before sb-admin's, so stopping propagation keeps the broken one from running.
	document.addEventListener('click', function (event) {
		var control = event.target.closest ? event.target.closest('.scroll-to-top') : null;
		if (!control) {
			return;
		}
		event.preventDefault();
		event.stopImmediatePropagation();
		window.scrollTo({ top: 0, behavior: 'smooth' });
	});
})();

/* Modal Map Functionality */

function LoadBingMap(id, latitude, longitude) {
	var map = new Microsoft.Maps.Map(document.getElementById('bingMap-modal-' + id), {
		center: new Microsoft.Maps.Location(latitude, longitude),
		mapTypeId: Microsoft.Maps.MapTypeId.aerial,
		zoom: 12
	});
	CreateScaledPushpin(map.getCenter(), 'img/hydrophone.png', .25, function (pin) {
		map.entities.push(pin);
	});
}

function CreateScaledPushpin(location, imgUrl, scale, callback) {
	var img = new Image();
	img.onload = function () {
		var c = document.createElement('canvas');
		c.width = img.width * scale;
		c.height = img.height * scale;

		var context = c.getContext('2d');

		//Draw scaled image
		context.drawImage(img, 0, 0, c.width, c.height);

		var pin = new Microsoft.Maps.Pushpin(location, {
			//Generate a base64 image URL from the canvas.
			icon: c.toDataURL(),

			//Anchor based on the center of the image.
			anchor: new Microsoft.Maps.Point(c.width / 2, c.height / 2)
		});

		if (callback) {
			callback(pin);
		}
	};

	img.src = imgUrl;
}

/* Spectrogram Functionality */

var wavesurfer = {}

/* Since resizing skews dimensions of image and player, we'll need to reset each time */

window.onresize = function () {
	ResizeActivePlayer();
}

function ResetPlayButton() {
	$('#play-' + wavesurfer.containerId)
		.removeClass()
		.addClass('fas fa-play-circle fa-3x');
}

function SetPlayButtonToSpinner() {
	$("#play-" + wavesurfer.containerId)
		.removeClass('fa-play-circle')
		.addClass('fa-spinner spinner');
}

function SetSpinnerButtonToPause() {
	$("#play-" + wavesurfer.containerId)
		.removeClass('spinner fa-spinner')
		.addClass('fa-pause-circle');
}

function SetSpinnerButtonToPlay() {
	$("#play-" + wavesurfer.containerId)
		.removeClass('spinner fa-spinner')
		.addClass('fa-play-circle');
}

function SetPlayButtonToPause() {
	$("#play-" + wavesurfer.containerId)
		.removeClass('fa-play-circle')
		.addClass('fa-pause-circle');
}

function SetPauseButtonToPlay() {
	$("#play-" + wavesurfer.containerId)
		.removeClass('fa-pause-circle')
		.addClass('fa-play-circle');
}

function ResetElapsedTime() {
	$("#elapsed-" + wavesurfer.containerId)
		.text('0.00')
}
function SetElapsedTime() {
	$("#elapsed-" + wavesurfer.containerId)
		.text(wavesurfer.getCurrentTime().toFixed(2))
}
function ResetDuration() {
	$("#duration-" + wavesurfer.containerId)
		.text('00.00')
}

function SetDuration() {
	$("#duration-" + wavesurfer.containerId).text(wavesurfer.getDuration().toFixed(2))
}

function SetMaximumVolume() {
	wavesurfer.setVolume(1);
}

function Spectrogram(containerId) {
	var image = $("#spectrogram-" + containerId)[0];

	var width = image.width;
	if (width % 2 != 0) {
		width += 1;
	}

	this.image = image;
	this.height = image.height;
	this.width = width;
}

function AdjustSizes(spectrogram) {
	// This is a funky hack to make the overlay and wavesurfer the correct size
	// When the wave width exceeds the image (should only happen on very large screens)

	if (wavesurfer.drawer.container.clientWidth > spectrogram.width) {
		spectrogram.image.width = wavesurfer.drawer.container.clientWidth;
	}

	wavesurfer.setHeight(spectrogram.image.height);
}

function IsPlayerActive() {
	return (wavesurfer.container != null);
}

function ResizeActivePlayer() {
	// The image can be gone, or belong to another detection, after a list reload.
	if (wavesurfer.container != undefined && $("#spectrogram-" + wavesurfer.containerId).length > 0) {
		spectrogram = new Spectrogram(wavesurfer.containerId);
		AdjustSizes(spectrogram);
		// Redraw now instead of waiting for wavesurfer's debounced responsive
		// redraw, so the progress cursor tracks the scaling image during a
		// drag. Same event the debounced handler fires, which redraws the
		// waveform and repositions the progress cursor.
		if (wavesurfer.isReady) {
			wavesurfer.drawer.fireEvent('redraw');
		}
	}
}

function DestroyActivePlayer() {

	if (wavesurfer.container != undefined) {
		ResetPlayButton();
		ResetElapsedTime();
		ResetDuration();

		wavesurfer.destroy();

		wavesurfer = {};
	}
}

function InitializeModalSpectrogram(modalId, audioUrl) {

	var containerId = 'modal-' + modalId;

	if (wavesurfer.container != undefined && wavesurfer.containerId != containerId) {
		DestroyActivePlayer();
	}

	// On a slow connection, Play can arrive after its card has left the page.
	if ($("#spectrogram-" + containerId).length === 0) {
		return;
	}

	var spectrogram = new Spectrogram(containerId);

	// The detector shades are drawn over the spectrogram image by
	// DrawRegionShades; the player only contributes the progress cursor
	// and the audio itself, so no regions plugin is needed.
	wavesurfer = WaveSurfer.create({
		container: '#waveform-' + containerId,
		waveColor: 'rgba(0,0,0,0)',
		progressColor: 'rgba(0,0,0,0)',
		loaderColor: 'purple',
		cursorColor: 'white',
		height: spectrogram.height,
		maxCanvasWidth: spectrogram.width,
		responsive: true,
		fillParent: true,
		// Clip instead of scroll: a window drag can briefly leave the canvas
		// wider than its container, blinking a scrollbar under the spectrogram.
		hideScrollbar: true
	})

	wavesurfer.containerId = containerId;

	// A dialog reused for another detection can still show the last player's state.
	ResetPlayButton();
	ResetElapsedTime();
	ResetDuration();
	SetPlayButtonToSpinner();

	wavesurfer.load(audioUrl);

	wavesurfer.on('ready', function () {
		SetMaximumVolume();
		AdjustSizes(spectrogram);
		SetSpinnerButtonToPlay();
		SetDuration();
	});

	// If the audio fails to load, reset the button so the failure is visible
	// instead of leaving the spinner stuck forever.
	wavesurfer.on('error', function (e) {
		console.error('Spectrogram audio failed to load: ' + e);
		SetSpinnerButtonToPlay();
	});

	// when something is happening, update
	wavesurfer.on('audioprocess', function () {
		SetElapsedTime();
	});

	// when seeking is used
	wavesurfer.on('seek', function () {
		SetElapsedTime();
		SetPlayButtonToPause();
		wavesurfer.play();
	});
}

function ToggleModalSpectrogram() {

	// Play can also arrive after its dialog has closed. Do not play unseen audio.
	var panel = wavesurfer.container?.closest('.modal');
	if (!panel?.classList.contains('show')) {
		if (panel) {
			DestroyActivePlayer();
		}
		return;
	}

	if (wavesurfer.isPlaying()) {
		SetPauseButtonToPlay();
		wavesurfer.pause();
	}
	else {
		SetPlayButtonToPause();
		wavesurfer.play();
	}
}

/* Region Shades (detector regions drawn over the spectrogram image) */

// The shades are the single source of truth for where the AI heard something:
// percentage-positioned strips over the responsive spectrogram image, in both
// the card and its modal, present before, during, and after playback. The
// player never draws its own regions, so the shades cannot jump, blink, or
// disappear across the playback lifecycle.
function DrawRegionShades(detectionId, audioUrl, regionsJson) {

	var regions = JSON.parse(regionsJson || '[]');

	// What the shades of this minute show. List pages reuse a card's component
	// for whichever minute lands in its position after a reload: the card is
	// rebuilt, but the modal keeps the shades of the minute that was there
	// before. So each overlay records the content it should show, the shades
	// record the content they were drawn from, and stale shades are replaced.
	var content = audioUrl + '|' + JSON.stringify(regions);

	// Looked up inside the container's own overlay, not by id in the whole
	// document: after a reload the same id can still sit in another card's modal.
	var shadesIn = function (overlay) {
		return overlay.querySelector(':scope > [data-regions]');
	};

	// Claims the container for this content and drops shades left from another
	// minute; returns the container when it still needs shades, else null.
	var needsShades = function (containerId) {

		var image = document.getElementById('spectrogram-' + containerId);
		var waveform = document.getElementById('waveform-' + containerId);

		if (image === null || waveform === null) {
			return null;
		}

		var overlay = waveform.parentElement;
		overlay.dataset.regionShades = content;

		var shades = shadesIn(overlay);

		if (shades !== null && shades.dataset.regions !== content) {
			shades.remove();
			shades = null;
		}

		return shades === null && regions.length > 0
			? { id: containerId, image: image, waveform: waveform, overlay: overlay }
			: null;
	};

	// Blazor re-renders the component many times; once every present container
	// has the right shades there is nothing left to draw, so skip the metadata probe.
	var containers = [needsShades('card-' + detectionId), needsShades('modal-' + detectionId)]
		.filter(function (container) { return container !== null; });

	if (containers.length === 0) {
		return;
	}

	var drawInto = function (container, duration) {

		var draw = function () {

			// Skip when a later call claimed the overlay for another minute, or
			// when this content is already drawn.
			if (container.overlay.dataset.regionShades !== content || shadesIn(container.overlay) !== null) {
				return;
			}

			// Absolutely positioned over the card-img-overlay, which tracks the
			// responsive spectrogram image, so the strips follow every resize
			// and the waveform below is not displaced out of the overlay.
			var shades = document.createElement('div');
			shades.id = 'regions-shades-' + container.id;
			shades.dataset.regions = content;
			shades.style.position = 'absolute';
			shades.style.top = '0';
			shades.style.left = '0';
			shades.style.width = '100%';
			shades.style.height = '100%';

			regions.forEach(function (region) {
				var strip = document.createElement('div');
				strip.className = 'wavesurfer-region';
				strip.style.position = 'absolute';
				strip.style.top = '0';
				strip.style.height = '100%';
				strip.style.left = (region.start / duration * 100) + '%';
				strip.style.width = ((region.end - region.start) / duration * 100) + '%';
				strip.style.backgroundColor = region.color;
				if (region.borderColor) {
					// Custom property because the border in ai-for-orcas.css is
					// !important; the var carries the per-model color through it.
					strip.style.setProperty('--region-color', region.borderColor);
				}
				if (region.model) {
					strip.title = region.model;
				}
				shades.appendChild(strip);
			});

			// Inserted below the waveform so the progress cursor stays visible
			// and seek clicks keep landing on the player.
			container.overlay.insertBefore(shades, container.waveform);
		};

		if (container.image.complete) {
			draw();
		}
		else {
			container.image.addEventListener('load', draw, { once: true });
		}
	};

	var drawForDuration = function (duration) {

		if (!isFinite(duration) || duration <= 0) {
			return;
		}

		containers.forEach(function (container) {
			drawInto(container, duration);
		});
	};

	// preload="metadata" fetches only the audio header, enough to know the clip duration
	var audio = document.createElement('audio');
	audio.preload = 'metadata';
	audio.src = audioUrl;

	audio.addEventListener('loadedmetadata', function () {
		drawForDuration(audio.duration);
	});

	// If the audio cannot load at all, still show where the AI heard something.
	// Every deployment produces 60 second clips (inference_segment_size), so a
	// fixed fallback keeps the strips close to their real place until playback
	// becomes available again.
	audio.addEventListener('error', function () {
		drawForDuration(60);
	});
}

// The latest ScrollCardIntoView request made on a dialog's history entry. A new
// object each time, so two requests for the same card can be told apart.
var cardScroll = null;

// After a submit re-renders the list, open the next candidate at its card top,
// spectrogram first, instead of wherever the previous card left the scroll.
function ScrollCardIntoView(detectionId) {

	var image = document.getElementById('spectrogram-card-' + detectionId);
	var card = image ? image.closest('.card') : null;

	if (card) {
		// A landscape card lands stacked, evidence first (class set by UpdateCardLayout).
		card.classList.remove('detection-split');
		card.scrollIntoView({ block: 'start' });
	}

	// Going back from the dialog's entry restores the list's earlier scroll.
	cardScroll = card && history.state?.detectionDialog ? { detectionId: detectionId } : null;
}

// Touch on a card spectrogram that has no player yet: create the player and
// start playback at the touched point, like the modal spectrogram does. When
// this card's player already exists, wavesurfer's own click-to-seek on the
// waveform handles the touch, so do nothing here.
function CardSpectrogramTouch(event, overlay) {

	var containerId = 'card-' + overlay.dataset.detectionId;

	if (wavesurfer.container != undefined && wavesurfer.containerId == containerId) {
		return;
	}

	var rect = overlay.getBoundingClientRect();
	var fraction = (event.clientX - rect.left) / rect.width;

	CardSpectrogram(overlay.dataset.detectionId, overlay.dataset.audioUri, fraction);
}

function CardSpectrogram(cardId, audioUrl, startFraction) {

	var containerId = 'card-' + cardId;

	if (wavesurfer.container != undefined && wavesurfer.containerId != containerId) {
		DestroyActivePlayer();
	}

	if (wavesurfer.container == undefined) {

		var spectrogram = new Spectrogram(containerId);

		// The detector shades are drawn over the spectrogram image by
		// DrawRegionShades; the player only contributes the progress cursor
		// and the audio itself, so no regions plugin is needed.
		wavesurfer = WaveSurfer.create({
			container: ('#waveform-' + containerId),
			waveColor: 'rgba(0,0,0,0)',
			progressColor: 'rgba(0,0,0,0)',
			loaderColor: 'purple',
			cursorColor: 'white',
			height: spectrogram.height,
			maxCanvasWidth: spectrogram.width,
			responsive: true,
			fillParent: true,
			// Same as the modal player: no scrollbar blink on resize.
			hideScrollbar: true
		})

		wavesurfer.containerId = containerId;

		SetPlayButtonToSpinner();

		wavesurfer.load(audioUrl);

		wavesurfer.on('ready', function () {
			SetMaximumVolume();
			AdjustSizes(spectrogram);
			SetSpinnerButtonToPause();
			SetDuration();
			// A touch created this player carrying where it landed; start
			// playback from that point (seekTo takes a 0..1 progress). The
			// seek handler below already calls play(), so calling it again
			// here would start a second buffer source.
			if (startFraction > 0) {
				wavesurfer.seekTo(startFraction);
			}
			else {
				wavesurfer.play();
			}
		});

		// If the audio fails to load, reset the button so the failure is visible
		// instead of leaving the spinner stuck forever. The region shades stay
		// in place either way.
		wavesurfer.on('error', function (e) {
			console.error('Spectrogram audio failed to load: ' + e);
			SetSpinnerButtonToPlay();
		});

		// when done playing, reset everything
		wavesurfer.on('finish', function () {
			DestroyActivePlayer();
		});

		// when something is happening, update elapsed time
		wavesurfer.on('audioprocess', function () {
			SetElapsedTime();
		});

		// when seeking is used
		wavesurfer.on('seek', function () {
			SetElapsedTime();
			SetPlayButtonToPause();
			wavesurfer.play();
		});
	}

	else if (wavesurfer.isPlaying()) {
		SetPauseButtonToPlay();
		wavesurfer.pause();
	}

	else {
		SetPlayButtonToPause();
		wavesurfer.play();
	}
}


// Give Details and Map a same-page history entry. Listen before Blazor so
// stepping between a dialog and its list does not rerender the current route.
(function () {
	var dialog = null;
	var pendingBack = null;
	var activeModal = null;
	// Detection panels from show until hidden, including both transitions.
	var showing = new WeakSet();
	// The entry this script last saw. Blazor's own pushes go unseen, but a push
	// from the list discards the dialog's entry. So if the list was seen last when
	// a dialog's entry is reached, the list is still showing.
	var position = here();

	function here() {
		return {
			url: location.href,
			index: history.state?._index ?? 0,
			dialogId: history.state?.detectionDialog
		};
	}

	// A dialog's entry has the same URL and Blazor index as the list below it.
	function sameList(a, b) {
		return a.url === b.url && a.index === b.index;
	}

	// Blazor can reuse a card's elements for another detection.
	function hasSamePanel(opened) {
		return opened.panel.isConnected && opened.panel.id === opened.dialogId;
	}

	function hasSameCard(opened) {
		return hasSamePanel(opened) && opened.trigger.isConnected;
	}

	function destroyPlayerIn(panel) {
		if (IsPlayerActive() && panel.contains(wavesurfer.container)) {
			DestroyActivePlayer();
		}
	}

	function isWaitingToReopen(opened) {
		var entry = here();
		return dialog === opened && !opened.visible &&
			sameList(entry, opened) && entry.dialogId === opened.dialogId;
	}

	function dropDialog() {
		var panel = dialog.panel;
		dialog = null;
		$(panel).modal('hide');
	}

	function addEntry(opened) {
		var state = { ...history.state, detectionDialog: opened.dialogId };
		// Take over an entry left by another dialog instead of stacking on it.
		if (history.state?.detectionDialog) {
			history.replaceState(state, '');
		} else {
			history.pushState(state, '');
			// A new entry is always the last one. If the history is longer when the
			// entry is reached again, another page follows it.
			history.replaceState({ ...state, lengthAtDialog: history.length }, '');
		}
		position = here();
	}

	// Browsers cap the history length, so also ask the Navigation API if there is one.
	function hasLaterPage() {
		return history.length > history.state.lengthAtDialog || window.navigation?.canGoForward;
	}

	function returnToList(entry = here()) {
		var pending = { entry, length: history.length };
		pendingBack = pending;
		history.back();
		if (!window.navigation) {
			// A same-turn route change can be lost by the time popstate
			// restores the list URL and history length. Check before traversal.
			queueMicrotask(function () {
				if (pendingBack === pending && !sameList(here(), entry)) {
					pending.interrupted = true;
				}
			});
		}
	}

	// Blazor can navigate before the asynchronous Back arrives, even while
	// keeping the same card on screen. A push or replace emits no popstate.
	window.navigation?.addEventListener('currententrychange', function (event) {
		if (pendingBack && (event.navigationType === 'push' || event.navigationType === 'replace')) {
			pendingBack.interrupted = true;
		}
	});

	// The browser has just restored the list's earlier scroll, or is about to.
	// Bootstrap also restores focus to the Map link when its fade ends. Wait
	// for both before repeating the portal's request for the next card.
	function repeatCardScroll(scroll, closingPanel) {
		if (!scroll) {
			return;
		}
		var list = position;
		cardScroll = scroll;
		if (closingPanel) {
			$(closingPanel).one('hidden.bs.modal', function () {
				requestAnimationFrame(restore);
			});
		} else {
			requestAnimationFrame(restore);
		}

		function restore() {
			// A newer request or another dialog replaces this one.
			if (cardScroll !== scroll) {
				return;
			}
			cardScroll = null;
			var entry = here();
			if (position === list && sameList(entry, list) && !entry.dialogId) {
				ScrollCardIntoView(scroll.detectionId);
			}
		}
	}

	function reopen(opened) {
		if (!isWaitingToReopen(opened)) {
			return;
		}
		// The list can reload while another modal is closing.
		if (!hasSameCard(opened)) {
			dialog = null;
			returnToList();
			return;
		}
		// Forward can arrive while Show Links is opening or closing.
		// Let Bootstrap finish releasing its focus trap and backdrop first.
		if (activeModal?.isConnected) {
			var other = $(activeModal);
			function dismiss() {
				// Back can cancel Forward before the other modal finishes opening.
				if (isWaitingToReopen(opened)) {
					other.modal('hide');
				}
			}
			other.one('shown.bs.modal', dismiss);
			other.one('hidden.bs.modal', function () {
				other.off('shown.bs.modal', dismiss);
				reopen(opened);
			});
			dismiss();
			return;
		}
		opened.trigger.click();
	}

	// A list reload, such as after Submit, can remove an open panel or reuse it for
	// another detection. Close it, so one recording cannot play under another's name.
	function closeWhenReplaced(opened) {
		var panel = opened.panel;
		var observer = new MutationObserver(function () {
			if (hasSamePanel(opened)) {
				return;
			}
			// Bootstrap shows a panel after its backdrop has faded in, and moves a
			// panel without a parent to the body. Give it one outside the document
			// so it cannot appear over the next page.
			if (!panel.parentNode) {
				document.createElement('div').appendChild(panel);
			}
			destroyPlayerIn(panel);
			// Ignored while the panel is opening; shown.bs.modal checks again.
			$(panel).modal('hide');
		});
		observer.observe(panel, { attributeFilter: ['id'] });
		// Direct children only, on each ancestor, since any of them can be removed.
		for (var node = panel.parentNode; node; node = node.parentNode) {
			observer.observe(node, { childList: true });
		}
		$(panel).one('hidden.bs.modal', function () { observer.disconnect(); });
	}

	window.addEventListener('popstate', function (event) {
		var from = position;
		var pending = pendingBack;
		var scroll = cardScroll;
		position = here();
		pendingBack = null;
		cardScroll = null;

		// The history menu can jump past the list. Let Blazor navigate,
		// but dismiss Bootstrap's backdrop even if the card is removed.
		if (dialog && !(sameList(position, dialog) && dialog.panel.isConnected)) {
			dropDialog();
		}

		if (position.dialogId) {
			if (dialog && dialog.dialogId === position.dialogId && hasSameCard(dialog)) {
				if (dialog.onList) {
					event.stopImmediatePropagation();
					dialog.onList = false;
					dialog.reopening = dialog.visible;
					if (!dialog.visible) {
						// Forward needs the same audio or map initialization as a click.
						reopen(dialog);
					}
					return;
				}
				// A reload can delay popstate until a new dialog is open on this entry.
				if (dialog.visible) {
					return;
				}
			}
			// The entry has no dialog to show. Keep moving so the moderator is not
			// left on an entry that looks the same as the list.
			if (dialog) {
				dropDialog();
			}
			// Blazor needs this event unless the list is already showing.
			var fromList = sameList(from, position) && !from.dialogId;
			if (fromList) {
				event.stopImmediatePropagation();
			}
			if (fromList && hasLaterPage()) {
				history.forward();
			} else {
				returnToList();
			}
			return;
		}

		if (pending && sameList(position, pending.entry)) {
			// Without the Navigation API a change in history length can still
			// reveal an intervening push. Let Blazor restore the list in that case.
			if (pending.interrupted || history.length !== pending.length) {
				if (dialog) {
					dropDialog();
				}
				return;
			}
			var returning = pending.entry;
			event.stopImmediatePropagation();
			if (dialog?.visible && dialog !== returning) {
				// A new dialog opened before the previous close reached the
				// list. Only now is it safe to create its history entry.
				addEntry(dialog);
			} else {
				dialog = returning.panel ? returning : null;
				if (dialog) {
					dialog.onList = true;
					repeatCardScroll(scroll);
				}
			}
			return;
		}

		if (dialog && !dialog.onList) {
			event.stopImmediatePropagation();
			dialog.onList = true;
			// Back can cancel Forward before the panel has even started to show.
			repeatCardScroll(scroll, dialog.visible ? dialog.panel : null);
			$(dialog.panel).modal('hide');
		}
	});

	// Bootstrap accepts show again while a closing panel's backdrop fades, then
	// removes the wrong backdrop. Ignore the panel's own buttons until it is hidden.
	window.addEventListener('click', function (event) {
		if (event.ctrlKey || event.metaKey || event.shiftKey) {
			return;
		}
		var trigger = event.target.closest?.('[data-modal-target], a[data-toggle="modal"]');
		var target = trigger?.dataset.modalTarget ?? trigger?.getAttribute('href');
		if (target && showing.has(document.getElementById(target.slice(1)))) {
			event.preventDefault();
			event.stopImmediatePropagation();
		}
	}, true);

	// jQuery and Bootstrap load after this script. Cards render dynamically.
	document.addEventListener('DOMContentLoaded', function () {
		$(document).on('show.bs.modal', '.modal', function (event) {
			if (event.isDefaultPrevented()) {
				return;
			}
			activeModal = this;
			$(this).one('hidden.bs.modal', function () {
				if (activeModal === this) {
					activeModal = null;
				}
			});
			if (!this.hasAttribute('data-detection-dialog') || !event.relatedTarget) {
				return;
			}
			showing.add(this);
			var opened = {
				...here(),
				dialogId: this.id,
				panel: this,
				trigger: event.relatedTarget,
				visible: true,
				onList: false,
				reopening: false
			};
			// Scope the pending traversal to the entry being dismissed. A
			// route change can replace that entry without firing popstate.
			if (pendingBack && (!sameList(pendingBack.entry, opened) ||
				history.state?.detectionDialog !== pendingBack.entry.dialogId)) {
				pendingBack = null;
			}
			dialog = opened;
			cardScroll = null;
			closeWhenReplaced(opened);
			if (!pendingBack && history.state?.detectionDialog !== this.id) {
				addEntry(opened);
			}

			// Bootstrap ignores hide during the opening transition. Bind to
			// the panel so cleanup also runs after it leaves the document.
			$(this).one('shown.bs.modal', function () {
				opened.reopening = false;
				if (dialog !== opened || opened.onList || !hasSamePanel(opened)) {
					$(this).modal('hide');
				}
			});

			$(this).one('hidden.bs.modal', function () {
				showing.delete(this);
				destroyPlayerIn(this);
				if (dialog !== opened) {
					// Bootstrap has just unlocked page scrolling, even if another
					// detection dialog opened while this one was closing.
					if (dialog?.visible) {
						document.body.classList.add('modal-open');
					}
					return;
				}
				opened.visible = false;
				if (opened.trigger.isConnected) {
					opened.trigger.focus({ preventScroll: true });
				}
				if (!pendingBack && history.state?.detectionDialog === opened.dialogId) {
					// Forward during the closing transition reopens the dialog.
					if (opened.reopening) {
						reopen(opened);
					} else {
						returnToList(opened);
					}
				}
			});
		});

		// A reload, or a return from another site, can start on a dialog's entry.
		if (position.dialogId) {
			returnToList();
		}
	});
})();

function OpenSpectrogramModal(event, anchor) {
	// Ctrl/Cmd/Shift clicks open the details page in a new tab or window instead.
	if (event.ctrlKey || event.metaKey || event.shiftKey) {
		return true;
	}

	DestroyActivePlayer();
	InitializeModalSpectrogram(anchor.dataset.detectionId, anchor.dataset.audioUri);
	$(anchor.dataset.modalTarget).modal('show', anchor);

	var containerId = 'modal-' + anchor.dataset.detectionId;

	// The player is created while the modal is still hidden, so it measures a
	// zero-width container. If the audio gets ready before the modal fade ends,
	// the waveform keeps that zero width and the progress cursor renders
	// invisible. Re-measure and redraw once the modal is actually visible.
	// The containerId check makes sure the player still belongs to this modal
	// in case another one was initialized before this modal finished showing.
	$(anchor.dataset.modalTarget).one('shown.bs.modal', function () {
		if (IsPlayerActive() && wavesurfer.containerId == containerId) {
			ResizeActivePlayer();
			if (wavesurfer.isReady) {
				wavesurfer.drawBuffer();
			}
		}
	});
	return false;
}
