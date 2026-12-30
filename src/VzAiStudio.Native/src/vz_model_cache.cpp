#include "vz_seg_engine.h"
#include "vz_patchcore.h"
#include "vz_efficientad.h"

namespace vz {

void release_infer_model_cache(const std::string& weights) {
    if (weights.empty()) return;
    release_seg_infer_cache(weights);
    release_unsuper_seg_infer_cache(weights);
    release_det_infer_cache(weights);
    release_detr_infer_cache(weights);
    patchcore::release_infer_cache(weights);
    efficientad::release_infer_cache(weights);
}

int seg_infer_model_cache_count() {
    return count_seg_infer_cache();
}

}  // namespace vz
