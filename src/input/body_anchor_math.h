#pragma once
#include <cmath>

namespace akvr::body {
// A turning body's planar bone offset must stay attached to that body. Keep
// vertical animation filtering independent, and retain the original filter when
// there is no matching fresh body anchor.
inline void filter_anchor_offset(float filtered[3],const float wanted[3],float blend,bool bodyAnchor) {
    for(int i=0;i<3;++i) {
        if(bodyAnchor && i<2) filtered[i]=wanted[i];
        else filtered[i]+=(wanted[i]-filtered[i])*blend;
    }
}

inline void anchor_eye(float eye[3],const float origin[3],const float offset[3],float yaw,
    float forwardCm,float upCm,float unitsPerCm,float sideCm=0.0f) {
    eye[0]=origin[0]+offset[0]+(std::cos(yaw)*forwardCm-std::sin(yaw)*sideCm)*unitsPerCm;
    eye[1]=origin[1]+offset[1]+(std::sin(yaw)*forwardCm+std::cos(yaw)*sideCm)*unitsPerCm;
    eye[2]=origin[2]+offset[2]+upCm*unitsPerCm;
}
}
