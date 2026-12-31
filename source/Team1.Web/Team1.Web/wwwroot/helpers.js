window.setSource = async (elementId, stream, contentType) => {
    const arrayBuffer = await stream.arrayBuffer();
    let blobOptions = {};
    if (contentType) {
        blobOptions['type'] = contentType;
    }
    const blob = new Blob([arrayBuffer], blobOptions);
    const url = URL.createObjectURL(blob);
    const element = document.getElementById(elementId);
    element.classList.remove("d-none");

    element.onload = () => {
        URL.revokeObjectURL(url);
    }
    element.src = url;
}

const carouselInstances = new Map();

function carouselInit(elementSelector, dotNetHelper) {
    const element = document.querySelector(elementSelector);
    if (!element) {
        return;
    }

    carouselInstances.get(element)?.destroy();

    const flkty = new Flickity(element, {
        wrapAround: true,
        groupCells: true,
        autoPlay: true,
        pageDots: false,
        lazyLoad: true
    });

    flkty.on('dragStart', () => dotNetHelper.invokeMethodAsync('DragStarted'));
    flkty.on('settle', () => dotNetHelper.invokeMethodAsync('Settled'));
    carouselInstances.set(element, flkty);
}

function carouselDispose(elementSelector) {
    const element = document.querySelector(elementSelector);
    const flkty = element && carouselInstances.get(element);
    if (flkty) {
        flkty.destroy();
        carouselInstances.delete(element);
    }
}

function BlazorDownloadFile(filename, contentType, content) {
    // Create the URL
    const file = new File([content], filename, { type: contentType });
    const exportUrl = URL.createObjectURL(file);

    // Create the <a> element and click on it
    const a = document.createElement("a");
    document.body.appendChild(a);
    a.href = exportUrl;
    a.download = filename;
    a.target = "_self";
    a.click();

    // We don't need to keep the object URL, let's release the memory
    // On older versions of Safari, it seems you need to comment this line...
    URL.revokeObjectURL(exportUrl);
}