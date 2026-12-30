#include "vz_json.h"
#include "vz_seg_engine.h"
#include "vz_utf8_path.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <fstream>
#include <sstream>
#include <string>
#include <vector>

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

namespace vz {
namespace {

struct GrayImage {
    int width = 0;
    int height = 0;
    std::vector<uint8_t> pix;
};

struct GradField {
    int width = 0;
    int height = 0;
    std::vector<float> gx;
    std::vector<float> gy;
    std::vector<float> mag;
};

struct EdgePoint {
    float x = 0;
    float y = 0;
    float dx = 0;
    float dy = 0;
};

struct TemplateModel {
    int class_id = 1;
    int width = 0;
    int height = 0;
    float cx = 0;
    float cy = 0;
    std::vector<EdgePoint> edges;
};

struct MatchHit {
    int class_id = 1;
    float x = 0;
    float y = 0;
    float angle_deg = 0;
    float scale = 1;
    float score = 0;
    float box_w = 0;
    float box_h = 0;
};

struct MatchConfig {
    float angle_min = -30;
    float angle_max = 30;
    float angle_step = 5;
    float scale_min = 0.9f;
    float scale_max = 1.1f;
    float scale_step = 0.05f;
    float min_score = 0.5f;
    int max_outputs = 8;
    float nms_iou = 0.3f;
    int roi_x = 0, roi_y = 0, roi_w = 0, roi_h = 0;
    int pyramid_levels = 3;
};

float clampf(float v, float lo, float hi) {
    return std::max(lo, std::min(hi, v));
}

bool read_file_bytes_local(const std::string& path, std::vector<uint8_t>& out) {
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    if (!in)
        return false;
    in.seekg(0, std::ios::end);
    auto n = static_cast<size_t>(in.tellg());
    in.seekg(0, std::ios::beg);
    out.resize(n);
    if (n)
        in.read(reinterpret_cast<char*>(out.data()), static_cast<std::streamsize>(n));
    return static_cast<bool>(in) || n == 0;
}

GrayImage to_gray(const unsigned char* image, int width, int height, int channels) {
    GrayImage g;
    g.width = width;
    g.height = height;
    g.pix.assign(static_cast<size_t>(width * height), 0);
    if (channels == 1) {
        g.pix.assign(image, image + width * height);
        return g;
    }
    for (int i = 0; i < width * height; ++i) {
        int r = image[i * 3], gv = image[i * 3 + 1], b = image[i * 3 + 2];
        g.pix[i] = static_cast<uint8_t>((r * 77 + gv * 150 + b * 29) >> 8);
    }
    return g;
}

GrayImage downsample(const GrayImage& src) {
    GrayImage d;
    d.width = std::max(1, src.width / 2);
    d.height = std::max(1, src.height / 2);
    d.pix.assign(static_cast<size_t>(d.width * d.height), 0);
    for (int y = 0; y < d.height; ++y) {
        for (int x = 0; x < d.width; ++x) {
            int x0 = std::min(src.width - 1, x * 2);
            int y0 = std::min(src.height - 1, y * 2);
            int x1 = std::min(src.width - 1, x0 + 1);
            int y1 = std::min(src.height - 1, y0 + 1);
            int s = src.pix[y0 * src.width + x0] + src.pix[y0 * src.width + x1] +
                    src.pix[y1 * src.width + x0] + src.pix[y1 * src.width + x1];
            d.pix[y * d.width + x] = static_cast<uint8_t>(s / 4);
        }
    }
    return d;
}

GradField sobel(const GrayImage& img) {
    GradField f;
    f.width = img.width;
    f.height = img.height;
    const int n = img.width * img.height;
    f.gx.assign(n, 0);
    f.gy.assign(n, 0);
    f.mag.assign(n, 0);
    auto at = [&](int x, int y) -> float {
        x = std::clamp(x, 0, img.width - 1);
        y = std::clamp(y, 0, img.height - 1);
        return img.pix[y * img.width + x];
    };
    for (int y = 0; y < img.height; ++y) {
        for (int x = 0; x < img.width; ++x) {
            float gx = -at(x - 1, y - 1) + at(x + 1, y - 1) - 2 * at(x - 1, y) + 2 * at(x + 1, y) - at(x - 1, y + 1) + at(x + 1, y + 1);
            float gy = -at(x - 1, y - 1) - 2 * at(x, y - 1) - at(x + 1, y - 1) + at(x - 1, y + 1) + 2 * at(x, y + 1) + at(x + 1, y + 1);
            int i = y * img.width + x;
            f.gx[i] = gx;
            f.gy[i] = gy;
            f.mag[i] = std::sqrt(gx * gx + gy * gy);
        }
    }
    return f;
}

void apply_mask(GradField& f, const std::vector<uint8_t>& mask) {
    if (mask.size() < static_cast<size_t>(f.width * f.height))
        return;
    for (int i = 0; i < f.width * f.height; ++i) {
        if (mask[i]) {
            f.gx[i] = 0;
            f.gy[i] = 0;
            f.mag[i] = 0;
        }
    }
}

TemplateModel build_template(int class_id, const GrayImage& img, const std::vector<uint8_t>& mask) {
    TemplateModel t;
    t.class_id = class_id;
    t.width = img.width;
    t.height = img.height;
    t.cx = (img.width - 1) * 0.5f;
    t.cy = (img.height - 1) * 0.5f;
    auto field = sobel(img);
    apply_mask(field, mask);
    float mag_sum = 0;
    int mag_n = 0;
    for (float m : field.mag) {
        if (m > 1.f) {
            mag_sum += m;
            ++mag_n;
        }
    }
    float thresh = mag_n == 0 ? 8.f : std::max(8.f, mag_sum / mag_n * 0.45f);
    for (int y = 1; y < img.height - 1; ++y) {
        for (int x = 1; x < img.width - 1; ++x) {
            int i = y * img.width + x;
            if (field.mag[i] < thresh)
                continue;
            float inv = 1.f / std::max(1e-6f, field.mag[i]);
            EdgePoint p;
            p.x = static_cast<float>(x) - t.cx;
            p.y = static_cast<float>(y) - t.cy;
            p.dx = field.gx[i] * inv;
            p.dy = field.gy[i] * inv;
            t.edges.push_back(p);
        }
    }
    // 邊緣點過多時均勻抽樣，避免大模板拖垮 CPU。
    if (t.edges.size() > 800) {
        std::vector<EdgePoint> slim;
        slim.reserve(800);
        double step = t.edges.size() / 800.0;
        for (int i = 0; i < 800; ++i)
            slim.push_back(t.edges[static_cast<size_t>(i * step)]);
        t.edges.swap(slim);
    }
    return t;
}

float sample_dir_dot(const GradField& f, float x, float y, float tdx, float tdy) {
    int ix = static_cast<int>(std::lround(x));
    int iy = static_cast<int>(std::lround(y));
    if (ix < 0 || iy < 0 || ix >= f.width || iy >= f.height)
        return 0;
    int i = iy * f.width + ix;
    float mag = f.mag[i];
    if (mag < 4.f)
        return 0;
    float inv = 1.f / mag;
    // 方向餘弦相似度：對亮度線性變化穩健。
    return (tdx * f.gx[i] + tdy * f.gy[i]) * inv;
}

float score_at(const GradField& field, const TemplateModel& templ, float cx, float cy, float angle_deg, float scale) {
    if (templ.edges.empty() || scale <= 0.05f)
        return 0;
    float rad = angle_deg * static_cast<float>(M_PI) / 180.f;
    float cs = std::cos(rad), sn = std::sin(rad);
    double acc = 0;
    int used = 0;
    for (const auto& e : templ.edges) {
        float rx = (e.x * cs - e.y * sn) * scale;
        float ry = (e.x * sn + e.y * cs) * scale;
        float rdx = e.dx * cs - e.dy * sn;
        float rdy = e.dx * sn + e.dy * cs;
        acc += sample_dir_dot(field, cx + rx, cy + ry, rdx, rdy);
        ++used;
    }
    if (used == 0)
        return 0;
    return static_cast<float>(acc / used);
}

float parabola_offset(float left, float center, float right) {
    float denom = left - 2.f * center + right;
    if (std::fabs(denom) < 1e-9f)
        return 0.f;
    float d = 0.5f * (left - right) / denom;
    return clampf(d, -0.75f, 0.75f);
}

void refine_subpixel(const GradField& field, const TemplateModel& templ, MatchHit& hit) {
    float cx = score_at(field, templ, hit.x, hit.y, hit.angle_deg, hit.scale);
    float xm = score_at(field, templ, hit.x - 1.f, hit.y, hit.angle_deg, hit.scale);
    float xp = score_at(field, templ, hit.x + 1.f, hit.y, hit.angle_deg, hit.scale);
    float ym = score_at(field, templ, hit.x, hit.y - 1.f, hit.angle_deg, hit.scale);
    float yp = score_at(field, templ, hit.x, hit.y + 1.f, hit.angle_deg, hit.scale);
    float nx = hit.x + parabola_offset(xm, cx, xp);
    float ny = hit.y + parabola_offset(ym, cx, yp);
    float refined = score_at(field, templ, nx, ny, hit.angle_deg, hit.scale);
    // 次像素取樣仍走最近鄰，分數變差時保留整數峰值，避免 NMS 改選錯誤角度。
    if (refined + 1e-6f >= hit.score) {
        hit.x = nx;
        hit.y = ny;
        hit.score = refined;
    }
}

float iou_box(const MatchHit& a, const MatchHit& b) {
    float ax0 = a.x - a.box_w * 0.5f, ay0 = a.y - a.box_h * 0.5f;
    float ax1 = a.x + a.box_w * 0.5f, ay1 = a.y + a.box_h * 0.5f;
    float bx0 = b.x - b.box_w * 0.5f, by0 = b.y - b.box_h * 0.5f;
    float bx1 = b.x + b.box_w * 0.5f, by1 = b.y + b.box_h * 0.5f;
    float ix0 = std::max(ax0, bx0), iy0 = std::max(ay0, by0);
    float ix1 = std::min(ax1, bx1), iy1 = std::min(ay1, by1);
    float iw = std::max(0.f, ix1 - ix0), ih = std::max(0.f, iy1 - iy0);
    float inter = iw * ih;
    float uni = a.box_w * a.box_h + b.box_w * b.box_h - inter;
    return uni <= 1e-6f ? 0 : inter / uni;
}

std::vector<MatchHit> nms(std::vector<MatchHit> hits, float iou_thr, int max_out) {
    std::sort(hits.begin(), hits.end(), [](const MatchHit& a, const MatchHit& b) { return a.score > b.score; });
    std::vector<MatchHit> kept;
    for (const auto& h : hits) {
        bool overlap = false;
        for (const auto& k : kept) {
            if (k.class_id == h.class_id && iou_box(k, h) >= iou_thr) {
                overlap = true;
                break;
            }
        }
        if (!overlap)
            kept.push_back(h);
        if (static_cast<int>(kept.size()) >= max_out)
            break;
    }
    return kept;
}

bool load_template_image(const Json& js, GrayImage& img, std::vector<uint8_t>& mask, std::string& error) {
    img.width = js.get_int("width");
    img.height = js.get_int("height");
    int channels = js.get_int("channels", 1);
    if (img.width < 4 || img.height < 4 || (channels != 1 && channels != 3)) {
        error = "幾何匹配模板寬高或通道數無效。";
        return false;
    }
    std::vector<uint8_t> raw;
    auto path = js.get_string("imagePath");
    int pixels = img.width * img.height;
    if (!read_file_bytes_local(path, raw) || static_cast<int>(raw.size()) < pixels * channels) {
        error = "無法讀取幾何匹配模板影像：" + path;
        return false;
    }
    img = to_gray(raw.data(), img.width, img.height, channels);
    mask.assign(pixels, 0);
    auto mask_path = js.get_string("maskPath");
    if (!mask_path.empty()) {
        if (!read_file_bytes_local(mask_path, raw) || static_cast<int>(raw.size()) < pixels) {
            error = "無法讀取幾何匹配不學習遮罩。";
            return false;
        }
        mask.assign(raw.begin(), raw.begin() + pixels);
    }
    return true;
}

MatchConfig parse_cfg(const Json& js) {
    MatchConfig c;
    c.angle_min = static_cast<float>(js.get_number("angleMinDeg", -30));
    c.angle_max = static_cast<float>(js.get_number("angleMaxDeg", 30));
    c.angle_step = std::max(0.5f, static_cast<float>(js.get_number("angleStepDeg", 5)));
    c.scale_min = std::max(0.2f, static_cast<float>(js.get_number("scaleMin", 0.9)));
    c.scale_max = std::max(c.scale_min, static_cast<float>(js.get_number("scaleMax", 1.1)));
    c.scale_step = std::max(0.01f, static_cast<float>(js.get_number("scaleStep", 0.05)));
    c.min_score = static_cast<float>(js.get_number("minScore", 0.5));
    c.max_outputs = std::clamp(js.get_int("maxOutputs", 8), 1, 256);
    c.nms_iou = clampf(static_cast<float>(js.get_number("nmsIou", 0.3)), 0.05f, 0.95f);
    c.roi_x = js.get_int("roiX", 0);
    c.roi_y = js.get_int("roiY", 0);
    c.roi_w = js.get_int("roiW", 0);
    c.roi_h = js.get_int("roiH", 0);
    c.pyramid_levels = std::clamp(js.get_int("pyramidLevels", 3), 1, 5);
    if (c.angle_max < c.angle_min)
        std::swap(c.angle_max, c.angle_min);
    return c;
}

}  // namespace

EngineResult geom_match_find(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels) {
    EngineResult result;
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1;
        result.error = "幾何匹配影像尺寸或通道無效。";
        return result;
    }
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) {
        result.code = 1;
        result.error = "幾何匹配組態 JSON 無效：" + err;
        return result;
    }
    if (!cfgj.has("templates") || cfgj.get("templates").type != Json::Type::Array || cfgj.get("templates").a.empty()) {
        result.code = 1;
        result.error = "幾何匹配至少需要一張模板。";
        return result;
    }

    MatchConfig cfg = parse_cfg(cfgj);
    std::vector<TemplateModel> templates;
    for (const auto& item : cfgj.get("templates").a) {
        GrayImage timg;
        std::vector<uint8_t> mask;
        if (!load_template_image(item, timg, mask, err)) {
            result.code = 1;
            result.error = err;
            return result;
        }
        auto model = build_template(std::max(1, item.get_int("classId", 1)), timg, mask);
        if (model.edges.size() < 8) {
            result.code = 1;
            result.error = "模板邊緣特徵不足，請框貼緊目標後再建立模板。";
            return result;
        }
        templates.push_back(std::move(model));
    }

    GrayImage search = to_gray(image, width, height, channels);
    std::vector<uint8_t> search_mask(static_cast<size_t>(width * height), 0);
    auto search_mask_path = cfgj.get_string("searchMaskPath");
    if (!search_mask_path.empty()) {
        std::vector<uint8_t> raw;
        if (!read_file_bytes_local(search_mask_path, raw) || static_cast<int>(raw.size()) < width * height) {
            result.code = 1;
            result.error = "無法讀取幾何匹配搜尋遮罩。";
            return result;
        }
        search_mask.assign(raw.begin(), raw.begin() + width * height);
    }

    int roi_x = std::clamp(cfg.roi_x, 0, width - 1);
    int roi_y = std::clamp(cfg.roi_y, 0, height - 1);
    int roi_w = cfg.roi_w > 0 ? cfg.roi_w : width;
    int roi_h = cfg.roi_h > 0 ? cfg.roi_h : height;
    roi_w = std::clamp(roi_w, 1, width - roi_x);
    roi_h = std::clamp(roi_h, 1, height - roi_y);

    std::vector<GrayImage> pyramid;
    pyramid.push_back(search);
    for (int lv = 1; lv < cfg.pyramid_levels; ++lv) {
        if (pyramid.back().width < 16 || pyramid.back().height < 16)
            break;
        pyramid.push_back(downsample(pyramid.back()));
    }

    std::vector<MatchHit> hits;
    for (const auto& templ : templates) {
        int top = static_cast<int>(pyramid.size()) - 1;
        auto field = sobel(pyramid[top]);
        float scale_lv = static_cast<float>(pyramid[top].width) / std::max(1, width);
        int step = std::max(1, static_cast<int>(std::lround(std::min(templ.width, templ.height) * scale_lv / 6.f)));
        std::vector<MatchHit> coarse;
        for (float ang = cfg.angle_min; ang <= cfg.angle_max + 1e-3f; ang += cfg.angle_step) {
            for (float sc = cfg.scale_min; sc <= cfg.scale_max + 1e-4f; sc += cfg.scale_step) {
                float tw = templ.width * sc * scale_lv;
                float th = templ.height * sc * scale_lv;
                int x0 = static_cast<int>(roi_x * scale_lv + tw * 0.5f);
                int y0 = static_cast<int>(roi_y * scale_lv + th * 0.5f);
                int x1 = static_cast<int>((roi_x + roi_w) * scale_lv - tw * 0.5f);
                int y1 = static_cast<int>((roi_y + roi_h) * scale_lv - th * 0.5f);
                x0 = std::clamp(x0, 0, field.width - 1);
                y0 = std::clamp(y0, 0, field.height - 1);
                x1 = std::clamp(x1, 0, field.width - 1);
                y1 = std::clamp(y1, 0, field.height - 1);
                for (int y = y0; y <= y1; y += step) {
                    for (int x = x0; x <= x1; x += step) {
                        float s = score_at(field, templ, static_cast<float>(x), static_cast<float>(y), ang, sc * scale_lv);
                        if (s < cfg.min_score * 0.75f)
                            continue;
                        MatchHit h;
                        h.class_id = templ.class_id;
                        h.x = x / std::max(1e-6f, scale_lv);
                        h.y = y / std::max(1e-6f, scale_lv);
                        h.angle_deg = ang;
                        h.scale = sc;
                        h.score = s;
                        h.box_w = templ.width * sc;
                        h.box_h = templ.height * sc;
                        coarse.push_back(h);
                    }
                }
            }
        }
        std::sort(coarse.begin(), coarse.end(), [](const MatchHit& a, const MatchHit& b) { return a.score > b.score; });
        if (coarse.size() > 40)
            coarse.resize(40);

        auto fine_field = sobel(search);
        apply_mask(fine_field, search_mask);
        for (auto cand : coarse) {
            MatchHit best = cand;
            best.score = -1;
            int rad = std::max(2, step * (1 << top));
            for (float ang = cand.angle_deg - cfg.angle_step; ang <= cand.angle_deg + cfg.angle_step + 1e-3f; ang += std::max(0.5f, cfg.angle_step * 0.5f)) {
                if (ang < cfg.angle_min - 1e-3f || ang > cfg.angle_max + 1e-3f)
                    continue;
                for (float sc = cand.scale - cfg.scale_step; sc <= cand.scale + cfg.scale_step + 1e-4f; sc += std::max(0.01f, cfg.scale_step * 0.5f)) {
                    if (sc < cfg.scale_min - 1e-4f || sc > cfg.scale_max + 1e-4f)
                        continue;
                    for (int dy = -rad; dy <= rad; dy += 1) {
                        for (int dx = -rad; dx <= rad; dx += 1) {
                            float x = cand.x + dx;
                            float y = cand.y + dy;
                            float s = score_at(fine_field, templ, x, y, ang, sc);
                            if (s > best.score) {
                                best.x = x;
                                best.y = y;
                                best.angle_deg = ang;
                                best.scale = sc;
                                best.score = s;
                                best.box_w = templ.width * sc;
                                best.box_h = templ.height * sc;
                            }
                        }
                    }
                }
            }
            if (best.score >= cfg.min_score) {
                refine_subpixel(fine_field, templ, best);
                best.x = clampf(best.x, 0.f, static_cast<float>(width));
                best.y = clampf(best.y, 0.f, static_cast<float>(height));
                hits.push_back(best);
            }
        }
    }

    auto kept = nms(std::move(hits), cfg.nms_iou, cfg.max_outputs);
    std::ostringstream os;
    os << "{\"ok\":true,\"hasLibTorch\":false,\"engine\":\"geom-match-cpu\",\"matches\":[";
    for (size_t i = 0; i < kept.size(); ++i) {
        const auto& h = kept[i];
        if (i)
            os << ",";
        os << "{\"classId\":" << h.class_id
           << ",\"x\":" << h.x
           << ",\"y\":" << h.y
           << ",\"angleDeg\":" << h.angle_deg
           << ",\"scale\":" << h.scale
           << ",\"score\":" << h.score << "}";
    }
    os << "],\"note\":\"傳統 Sobel 邊緣方向餘弦金字塔匹配，純 CPU，不依賴 LibTorch。\"}";
    result.json = os.str();
    result.code = 0;
    return result;
}

}  // namespace vz
