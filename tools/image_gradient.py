"""Remove single-color glyphs from a locally smooth gradient."""

from statistics import median


def channel_distance(first, second):
    return max(abs(a - b) for a, b in zip(first, second))


def median_rgb(pixels):
    return tuple(round(median(channel)) for channel in zip(*(pixel[:3] for pixel in pixels)))


def gradient_ink(image, area, text_box):
    """Return a cleaned crop and its ink color, or None if the layers are ambiguous."""
    left, top, right, bottom = area
    if not (3 <= left < right <= image.width - 3 and 0 <= top < bottom <= image.height):
        return None
    region = image.crop((left - 3, top, right + 3, bottom))
    if region.getchannel("A").getextrema()[0] < 250:
        return None

    pixels = region.load()
    width, height = right - left, bottom - top
    rails = []
    for y in range(height):
        sides = [median_rgb([pixels[x, y] for x in range(start, start + 3)]) for start in (0, width + 3)]
        if any(channel_distance(pixels[start + dx, y][:3], color) > 13
               for start, color in zip((0, width + 3), sides) for dx in range(3)):
            return None
        if rails and any(channel_distance(a, b) > 14 for a, b in zip(rails[-1], sides)):
            return None
        rails.append(sides)

    cleaned = image.crop(area)
    output = cleaned.load()
    samples = []
    for y, (start, end) in enumerate(rails):
        for x in range(width):
            fraction = (x + 2) / (width + 3)
            background = tuple(round(a + (b - a) * fraction) for a, b in zip(start, end))
            pixel = pixels[x + 3, y][:3]
            contrast = channel_distance(pixel, background)
            if contrast <= 15:
                continue
            if not (text_box[0] - 2 <= left + x < text_box[2] + 2 and
                    text_box[1] - 2 <= top + y < text_box[3] + 2):
                if contrast > 26:
                    return None
                continue
            samples.append((x, y, pixel, background, contrast))

    cores = [pixel for _, _, pixel, _, contrast in samples if contrast >= 55]
    box_pixels = (text_box[2] - text_box[0]) * (text_box[3] - text_box[1])
    if len(cores) < max(8, box_pixels * .035) or len(samples) > box_pixels * .8:
        return None
    foreground = median_rgb(cores)
    for x, y, pixel, background, contrast in samples:
        delta = [a - b for a, b in zip(foreground, background)]
        magnitude = sum(value * value for value in delta)
        if magnitude < 2500:
            return None
        alpha = sum((a - b) * direction for a, b, direction in zip(pixel, background, delta)) / magnitude
        estimated = tuple(b + alpha * direction for b, direction in zip(background, delta))
        error = channel_distance(pixel, estimated)
        if alpha < .12 and (contrast <= 32 or (contrast <= 43 and error <= 14)):
            continue  # Block compression and small highlights can shift the background color.
        if not .12 <= alpha <= 1.25 or error > (32 if alpha >= .5 else 25):
            return None
        output[x, y] = (*background, pixels[x + 3, y][3])
    return cleaned, foreground
