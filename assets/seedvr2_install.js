// addInstallButton(groupId, featureId, installId, buttonText)
// Place install button in the SeedVR2 group itself.
// Group IDs are derived from group names and only keep lowercase letters:
// "SeedVR2 Upscaler" => "seedvrupscaler"
addInstallButton('seedvrupscaler', 'seedvr2_upscaler', 'seedvr2_upscaler', 'Install SeedVR2 Upscaler Node');
addInstallButton('seedvrupscaler', 'seedvr2_image_upscaler', 'seedvr2_image_upscaler', 'Install SeedVR2 Image Upscaler Node');

// Add SeedVR2 Upscale button to image/video context menus via SwarmUI's registerMediaButton API
(function() {
    if (typeof registerMediaButton !== 'function') {
        console.warn('SeedVR2: registerMediaButton is not available - SwarmUI version may be too old');
        return;
    }

    let videoExtensions = ['mp4', 'webm', 'gif', 'mov', 'avi', 'mkv'];

    registerMediaButton(
        'SeedVR2 Upscale',
        (src) => {
            if (typeof currentBackendFeatureSet === 'undefined' || !currentBackendFeatureSet.includes('seedvr2_upscaler')) {
                let message = 'SeedVR2 Upscaler is not available on the current backend. Please install or enable the SeedVR2 Upscaler node first.';
                console.warn('SeedVR2: ' + message);
                showError(message);
                return;
            }

            let isDataImage = src.startsWith('data:');
            let isDataVideo = isDataImage && src.toLowerCase().startsWith('data:video/');
            let isVideo = isDataVideo;
            if (!isDataImage) {
                let extension = src.split('.').pop().toLowerCase().split('?')[0];
                isVideo = videoExtensions.includes(extension);
            }

            // Data URL videos are not supported
            if (isDataVideo) {
                showError('SeedVR2 Upscale needs a saved video. This video was not saved, so it cannot be upscaled.');
                return;
            }

            let input_overrides = { 'images': 1 };

            if (isDataImage) {
                input_overrides['seedvr2imagefile'] = src;
            } else {
                // Keep a path that already names its output root, as it may be in another user's folder (eg an admin browsing their outputs).
                // getImageFullSrc would strip the user, and the path would then point into the current user's folder instead.
                let filePath = src;
                if (filePath.startsWith('http://') || filePath.startsWith('https://')) {
                    filePath = filePath.substring(filePath.indexOf('/', filePath.indexOf('/') + 2));
                }
                if (filePath.startsWith('/')) {
                    filePath = filePath.substring(1);
                }
                filePath = filePath.split('?')[0];
                if (!filePath.startsWith('View/') && !filePath.startsWith('Output/')) {
                    filePath = getImageOutPrefix() + '/' + getImageFullSrc(src);
                }
                if (isVideo) {
                    input_overrides['seedvr2videofile'] = filePath;
                } else {
                    input_overrides['seedvr2imagefile'] = filePath;
                }
            }

            // Read SeedVR2 params from UI (fixes issue #14)
            // Note: SwarmUI strips "2" from "SeedVR2" when creating element IDs
            let seedvr2Params = [
                'seedvrpresetmodel', 'seedvrupscaleby', 'seedvrresolution', 'seedvrblockswap',
                'seedvrcolorcorrection', 'seedvrstepmode', 'seedvrsteppredownscale', 'seedvrtiledvae',
                'seedvrlatentnoise', 'seedvrinputnoise', 'seedvrcachemodel', 'seedvrattentionmode', 'seedvrtorchcompile',
                'seedvrvaeoffloaddevice', 'seedvrvideobatchsize', 'seedvrtemporaloverlap', 'seedvruniformbatchsize',
                'seedvrimagetilesize', 'seedvrimagemaskblur', 'seedvrimagetileoverlap',
                'seedvrimagetileupscaleresolution', 'seedvrimagetilingstrategy', 'seedvrimageantialiasingstrength',
                'seedvrimageblendingmethod', 'seedvrsourceexif',
            ];

            for (let paramId of seedvr2Params) {
                let elem = document.getElementById('input_' + paramId);
                if (elem) {
                    // Skip toggleable params whose toggle is off (same logic as simpletab.js)
                    let toggleElem = document.getElementById('input_' + paramId + '_toggle');
                    if (toggleElem && !toggleElem.checked) {
                        continue;
                    }
                    let val = typeof getInputVal === 'function' ? getInputVal(elem, true) : elem.value;
                    if (val != null && val !== '') {
                        input_overrides[paramId] = val;
                    }
                }
            }

            // The subgroup's own marker param is only collected if the main group is enabled too, but this button works without that.
            let tiledToggle = document.getElementById('input_group_content_seedvrimageupscalernode_toggle');
            if (tiledToggle && tiledToggle.checked && currentBackendFeatureSet.includes('seedvr2_image_upscaler')) {
                input_overrides['seedvruseimageupscalernode'] = true;
            }

            if (!input_overrides['seedvrpresetmodel']) {
                input_overrides['seedvrpresetmodel'] = 'seedvr2-auto';
            }

            // The server reads the metadata of the source file itself (fixes issue #12), but unsaved images don't have any embedded.
            // currentMetadataVal belongs to the displayed media (currentImgSrc), but the button can be clicked on any batch card,
            // each of which stores its own metadata.
            let extraMetadata = {};
            if (isDataImage) {
                let sourceMetadata = src == currentImgSrc ? currentMetadataVal : null;
                if (!sourceMetadata) {
                    let batchArea = document.getElementById('current_image_batch');
                    let cards = batchArea ? batchArea.getElementsByClassName('image-block') : [];
                    for (let i = 0; i < cards.length; i++) {
                        if (cards[i].dataset.src == src) {
                            sourceMetadata = cards[i].dataset.metadata;
                            break;
                        }
                    }
                }
                if (sourceMetadata) {
                    extraMetadata['seedvr2_source_metadata'] = interpretMetadata(sourceMetadata);
                }
            }

            // Only send what is relevant to the upscale, similar to core's "Run SeedVR" button. Notably excludes the base model: without one,
            // any backend can take the request, and doesn't load a model for it. The server also filters the input (IsFileUpscaleParam in the
            // C# code), which covers the contents of presets. Those are retained because they may contain SeedVR2 settings.
            let retained = new Set([...Object.keys(input_overrides), 'seed', 'colordepth', 'videoformat', 'presets']);
            for (let param of gen_param_types) {
                if (param.always_retain) {
                    retained.add(param.id);
                    continue;
                }
                for (let group = param.original_group || param.group; group; group = group.parent) {
                    if (group.id == 'seedvrupscaler') {
                        retained.add(param.id);
                        break;
                    }
                }
            }
            let filterInput = (input) => {
                for (let key of Object.keys(input)) {
                    if (!retained.has(key)) {
                        delete input[key];
                    }
                }
                input['extra_metadata'] = extraMetadata;
            };

            if (typeof mainGenHandler !== 'undefined' && mainGenHandler.doGenerate) {
                // Skip the check that a base model is selected. Without that check, doGenerate collects and sends the input before it returns.
                let validateModel = mainGenHandler.validateModel;
                mainGenHandler.validateModel = false;
                try {
                    mainGenHandler.doGenerate(input_overrides, {}, filterInput);
                }
                finally {
                    mainGenHandler.validateModel = validateModel;
                }
            }
        },
        'Upscale this image/video using SeedVR2 AI upscaler',
        ['image', 'video'],  // mediaTypes: not for audio
        false,  // isDefault: stays in "More" dropdown
        true    // showInHistory
    );
})();
