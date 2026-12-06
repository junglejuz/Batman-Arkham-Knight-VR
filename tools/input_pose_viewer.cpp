// Native inspection tool. No OpenXR calls, game hooks, network, or GPU dependency.
#define NOMINMAX
#include <windows.h>
#include <commctrl.h>
#include <commdlg.h>
#include <shellapi.h>
#include "../src/input/input_trace_reader.h"
#include <cmath>
#include <algorithm>
#include <cwchar>

namespace {
using namespace akvr::trace;
Reader reader;
Frame current{};
uint32_t index = 0;
HWND slider = nullptr, playButton = nullptr;
bool playing = false;
uint64_t playTick = 0; int64_t playTime = 0;
int viewMode = 0;
HFONT font = nullptr, titleFont = nullptr;
const COLORREF Background = RGB(15,20,28), Text = RGB(222,230,239), Muted = RGB(135,152,170);
const COLORREF LeftColor = RGB(76,199,216), RightColor = RGB(244,180,92);
void text(HDC dc, int x, int y, const wchar_t* value, COLORREF color = Text) {
    SetTextColor(dc,color); TextOutW(dc,x,y,value,static_cast<int>(wcslen(value)));
}
void line(HDC dc, POINT a, POINT b, COLORREF color, int width = 1) {
    HPEN pen = CreatePen(PS_SOLID,width,color); auto old = SelectObject(dc,pen);
    MoveToEx(dc,a.x,a.y,nullptr); LineTo(dc,b.x,b.y); SelectObject(dc,old); DeleteObject(pen);
}
struct Vec { float x,y,z; };
Vec rotate(const Pose& pose, Vec v) {
    float x=pose.q[0],y=pose.q[1],z=pose.q[2],w=pose.q[3];
    const float n = std::sqrt(x*x+y*y+z*z+w*w);
    if (!std::isfinite(n) || n < .001f) return {};
    x/=n; y/=n; z/=n; w/=n;
    const Vec t{2*(y*v.z-z*v.y),2*(z*v.x-x*v.z),2*(x*v.y-y*v.x)};
    return {v.x+w*t.x+y*t.z-z*t.y,v.y+w*t.y+z*t.x-x*t.z,v.z+w*t.z+x*t.y-y*t.x};
}
POINT project(Vec p, RECT area) {
    const float scale = std::min((area.right-area.left)/3.7f,(area.bottom-area.top)/2.5f);
    float x=p.x*.86f+p.z*.5f, y=-p.y*.92f+p.z*.28f;
    if (viewMode == 1) { x=p.x; y=-p.y; }
    if (viewMode == 2) { x=p.x; y=p.z; }
    const float baseY = viewMode == 2 ? .5f : .88f;
    return {static_cast<LONG>((area.left+area.right)*.5f+x*scale),
        static_cast<LONG>(area.top+(area.bottom-area.top)*baseY+y*scale)};
}
bool drawable(const Pose& pose) {
    return pose.active && (pose.flags & XR_SPACE_LOCATION_POSITION_VALID_BIT) &&
        std::isfinite(pose.p[0]) && std::isfinite(pose.p[1]) && std::isfinite(pose.p[2]) &&
        std::fabs(pose.p[0]) < 20 && std::fabs(pose.p[1]) < 20 && std::fabs(pose.p[2]) < 20;
}
void draw_pose(HDC dc, RECT area, const Pose& pose, const wchar_t* label, COLORREF color, bool ray) {
    if (!drawable(pose)) return;
    const Vec origin{pose.p[0],pose.p[1],pose.p[2]};
    const POINT point = project(origin,area);
    HBRUSH brush = CreateSolidBrush(color); auto old = SelectObject(dc,brush);
    Ellipse(dc,point.x-5,point.y-5,point.x+5,point.y+5); SelectObject(dc,old); DeleteObject(brush);
    text(dc,point.x+9,point.y-18,label,color);
    if (!(pose.flags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT)) return;
    const Vec directions[] = {{.13f,0,0},{0,.13f,0},{0,0,.13f},{0,0,-.65f}};
    const COLORREF colors[] = {RGB(228,100,102),RGB(125,194,126),RGB(111,148,225),color};
    for (unsigned i=0;i<(ray?4u:3u);++i) {
        const auto d=rotate(pose,directions[i]);
        line(dc,point,project({origin.x+d.x,origin.y+d.y,origin.z+d.z},area),colors[i],i==3?2:1);
    }
}
void draw(HDC dc, int width, int height) {
    RECT full{0,0,width,height}; HBRUSH bg=CreateSolidBrush(Background); FillRect(dc,&full,bg); DeleteObject(bg);
    SetBkMode(dc,TRANSPARENT); SelectObject(dc,font);
    SelectObject(dc,titleFont); text(dc,24,20,L"AKVR  /  INPUT LAB"); SelectObject(dc,font);
    const wchar_t* source = reader.source()==Source::Synthetic ? L"SYNTHETIC DEMO" :
        reader.source()==Source::SimulatedRuntime ? L"SIMULATED OPENXR RUNTIME" : L"RECORDED OPENXR INPUT";
    text(dc,24,55,reader.count()?source:L"Open an .aktrace recording to inspect head and controller poses",RightColor);
    text(dc,24,80,L"Inspection only. No game input or headset acceptance.  Space: play/pause   Arrows: step   V: view   O: open",Muted);
    if (!reader.count()) return;
    const int side=std::max(width-350,450);
    RECT area{24,138,side-24,height-100};
    wchar_t label[512];
    swprintf_s(label,L"%s view   |   %s space   |   meters",viewMode==0?L"Isometric":viewMode==1?L"Front":L"Top",current.space==2?L"STAGE":L"LOCAL");
    text(dc,24,112,label,Muted);
    const int saved=SaveDC(dc); IntersectClipRect(dc,area.left,area.top,area.right,area.bottom);
    for (int i=-3;i<=3;++i) {
        const float n=i*.5f;
        if(viewMode==1) {
            line(dc,project({n,0,0},area),project({n,2.1f,0},area),RGB(34,46,59));
            line(dc,project({-1.5f,n+1.5f,0},area),project({1.5f,n+1.5f,0},area),RGB(34,46,59));
        } else {
            line(dc,project({n,0,-1.5f},area),project({n,0,1.5f},area),RGB(34,46,59));
            line(dc,project({-1.5f,0,n},area),project({1.5f,0,n},area),RGB(34,46,59));
        }
    }
    const POINT origin=project({0,0,0},area);
    line(dc,origin,project({.5f,0,0},area),RGB(228,100,102),2);
    line(dc,origin,project({0,.5f,0},area),RGB(125,194,126),2);
    line(dc,origin,project({0,0,-.5f},area),RGB(111,148,225),2);
    text(dc,origin.x+8,origin.y+8,L"origin",Muted);
    draw_pose(dc,area,current.head,L"HMD",Text,true);
    draw_pose(dc,area,current.hands[0].grip,L"L grip",LeftColor,false);
    draw_pose(dc,area,current.hands[0].aim,L"L aim",LeftColor,true);
    draw_pose(dc,area,current.hands[1].grip,L"R grip",RightColor,false);
    draw_pose(dc,area,current.hands[1].aim,L"R aim",RightColor,true);
    RestoreDC(dc,saved);
    int y=116;
    swprintf_s(label,L"Frame %u / %u     sample %llu",index+1,reader.count(),current.sequence); text(dc,side,y,label); y+=25;
    swprintf_s(label,L"Ready %u   Focused %u   XR result %d",current.ready,current.focused,current.result); text(dc,side,y,label); y+=25;
    swprintf_s(label,L"Input CPU %.2f us",current.sampleUs); text(dc,side,y,label,Muted); y+=35;
    for(unsigned h=0;h<2;++h) {
        const auto& hand=current.hands[h]; const auto color=h?RightColor:LeftColor;
        text(dc,side,y,h?L"RIGHT CONTROLLER":L"LEFT CONTROLLER",color); y+=25;
        swprintf_s(label,L"Grip: active %u   valid %c%c   tracked %c%c",hand.grip.active,
            hand.grip.flags&XR_SPACE_LOCATION_POSITION_VALID_BIT?L'P':L'-',hand.grip.flags&XR_SPACE_LOCATION_ORIENTATION_VALID_BIT?L'O':L'-',
            hand.grip.flags&XR_SPACE_LOCATION_POSITION_TRACKED_BIT?L'P':L'-',hand.grip.flags&XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT?L'O':L'-');
        text(dc,side,y,label); y+=22;
        swprintf_s(label,L"xyz  %+.3f  %+.3f  %+.3f m",hand.grip.p[0],hand.grip.p[1],hand.grip.p[2]); text(dc,side,y,label,Muted); y+=22;
        swprintf_s(label,L"Aim: active %u   flags 0x%llx",hand.aim.active,hand.aim.flags); text(dc,side,y,label); y+=22;
        swprintf_s(label,L"Trigger %.2f %s   Grip %.2f %s",hand.trigger,hand.active&1?L"on":L"--",hand.squeeze,hand.active&2?L"on":L"--"); text(dc,side,y,label); y+=22;
        swprintf_s(label,L"Stick %+.2f %+.2f %s",hand.stick[0],hand.stick[1],hand.active&4?L"on":L"--"); text(dc,side,y,label); y+=22;
        const wchar_t* names[]={L"Stick click",L"X/A",L"Y/B",L"Trigger touch",L"Stick touch",L"X/A touch",L"Y/B touch",L"Thumbrest touch"};
        for(unsigned b=0;b<8;b+=2) {
            swprintf_s(label,L"%s %s    %s %s",names[b],hand.active&(1u<<(b+3))?(hand.buttons&(1u<<b)?L"1":L"0"):L"--",
                names[b+1],hand.active&(1u<<(b+4))?(hand.buttons&(1u<<(b+1))?L"1":L"0"):L"--"); text(dc,side,y,label,Muted); y+=20;
        }
        y+=20;
    }
    text(dc,24,height-78,L"Axes: X right (red)   Y up (green)   -Z forward (blue). Missing position validity hides the pose.",Muted);
}
bool load(const wchar_t* path) {
    playing=false; index=0;
    if(reader.open(path) && reader.read(0,current)) return true;
    reader.close(); current={}; return false;
}
bool select_frame(uint32_t value, HWND window) {
    Frame frame{};
    if (!reader.read(value,frame)) {
        playing=false; SetWindowTextW(window,L"AKVR Input Lab - invalid frame/checksum"); return false;
    }
    current=frame; index=value;
    SendMessageW(slider,TBM_SETPOS,TRUE,index); InvalidateRect(window,nullptr,FALSE); return true;
}
void choose(HWND window) {
    wchar_t path[MAX_PATH]{}; OPENFILENAMEW open{sizeof(open)};
    open.hwndOwner=window; open.lpstrFilter=L"AKVR input traces\0*.aktrace\0\0"; open.lpstrFile=path; open.nMaxFile=MAX_PATH;
    open.Flags=OFN_FILEMUSTEXIST|OFN_PATHMUSTEXIST|OFN_NOCHANGEDIR;
    if(GetOpenFileNameW(&open)) {
        if(!load(path)) MessageBoxW(window,L"Invalid, truncated, empty or unsupported trace (limit 256 MiB).",L"AKVR Input Lab",MB_OK);
        SendMessageW(slider,TBM_SETRANGE,TRUE,MAKELPARAM(0,0));
        SendMessageW(slider,TBM_SETRANGEMAX,TRUE,reader.count()?reader.count()-1:0);
        SetWindowTextW(window,path); InvalidateRect(window,nullptr,FALSE);
    }
}
void toggle() { if(reader.count()) { playing=!playing; playTick=GetTickCount64(); playTime=current.time; } }
LRESULT CALLBACK procedure(HWND window,UINT message,WPARAM w,LPARAM l) {
    switch(message) {
    case WM_CREATE:
        CreateWindowW(L"BUTTON",L"Open trace",WS_CHILD|WS_VISIBLE,24,0,110,28,window,reinterpret_cast<HMENU>(1),nullptr,nullptr);
        playButton=CreateWindowW(L"BUTTON",L"Play / pause",WS_CHILD|WS_VISIBLE,145,0,110,28,window,reinterpret_cast<HMENU>(2),nullptr,nullptr);
        slider=CreateWindowW(TRACKBAR_CLASSW,L"",WS_CHILD|WS_VISIBLE|TBS_HORZ,270,0,650,28,window,reinterpret_cast<HMENU>(3),nullptr,nullptr);
        SendMessageW(slider,TBM_SETRANGEMAX,TRUE,reader.count()?reader.count()-1:0); SetTimer(window,1,16,nullptr); return 0;
    case WM_SIZE: {
        const int height=HIWORD(l),width=LOWORD(l);
        HWND button=GetDlgItem(window,1); MoveWindow(button,24,height-40,110,28,TRUE);
        MoveWindow(playButton,145,height-40,110,28,TRUE); MoveWindow(slider,270,height-40,std::max(200,width-294),28,TRUE);
        InvalidateRect(window,nullptr,FALSE); return 0;
    }
    case WM_GETMINMAXINFO: reinterpret_cast<MINMAXINFO*>(l)->ptMinTrackSize={1120,850}; return 0;
    case WM_COMMAND: if(LOWORD(w)==1) choose(window); if(LOWORD(w)==2) toggle(); SetFocus(window); return 0;
    case WM_HSCROLL:
        playing=false; if(reader.count()) select_frame(static_cast<uint32_t>(SendMessageW(slider,TBM_GETPOS,0,0)),window);
        if(LOWORD(w)==TB_ENDTRACK) SetFocus(window); return 0;
    case WM_LBUTTONDOWN: SetFocus(window); return 0;
    case WM_KEYDOWN:
        if(w==VK_SPACE) toggle();
        if(w=='O') choose(window);
        if(w=='V') { viewMode=(viewMode+1)%3; InvalidateRect(window,nullptr,FALSE); }
        if(w==VK_RIGHT && index+1<reader.count()) { playing=false; select_frame(index+1,window); }
        if(w==VK_LEFT && index>0) { playing=false; select_frame(index-1,window); }
        return 0;
    case WM_TIMER:
        if(playing && reader.count()) {
            const auto elapsed=static_cast<int64_t>(std::min<ULONGLONG>(GetTickCount64()-playTick,86400000))*1000000;
            const auto target=playTime>INT64_MAX-elapsed?INT64_MAX:playTime+elapsed;
            for(unsigned n=0;n<256 && index+1<reader.count();++n) {
                Frame next{}; if(!reader.read(index+1,next)) { playing=false; break; }
                if(next.time<current.time) { playing=false; break; }
                if(next.time>target) break;
                select_frame(index+1,window);
            }
            if(index+1==reader.count()) playing=false;
        }
        return 0;
    case WM_PAINT: {
        PAINTSTRUCT paint{}; HDC dc=BeginPaint(window,&paint); RECT rect{}; GetClientRect(window,&rect);
        HDC buffer=CreateCompatibleDC(dc); HBITMAP bitmap=CreateCompatibleBitmap(dc,rect.right,rect.bottom); auto old=SelectObject(buffer,bitmap);
        draw(buffer,rect.right,rect.bottom); BitBlt(dc,0,0,rect.right,rect.bottom,buffer,0,0,SRCCOPY);
        SelectObject(buffer,old); DeleteObject(bitmap); DeleteDC(buffer); EndPaint(window,&paint); return 0;
    }
    case WM_ERASEBKGND: return 1;
    case WM_DESTROY: PostQuitMessage(0); return 0;
    }
    return DefWindowProcW(window,message,w,l);
}
int render(const wchar_t* output) {
    constexpr int width=1260,height=920;
    BITMAPINFO info{}; info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER); info.bmiHeader.biWidth=width;
    info.bmiHeader.biHeight=-height; info.bmiHeader.biPlanes=1; info.bmiHeader.biBitCount=32; info.bmiHeader.biCompression=BI_RGB;
    void* pixels=nullptr; HDC dc=CreateCompatibleDC(nullptr);
    HBITMAP bitmap=CreateDIBSection(dc,&info,DIB_RGB_COLORS,&pixels,nullptr,0);
    if(!dc||!bitmap) return 1;
    auto old=SelectObject(dc,bitmap); draw(dc,width,height); GdiFlush();
    FILE* file=nullptr; _wfopen_s(&file,output,L"wb"); int result=1;
    if(file) {
        BITMAPFILEHEADER header{}; header.bfType=0x4d42; header.bfOffBits=sizeof(header)+sizeof(BITMAPINFOHEADER);
        header.bfSize=header.bfOffBits+width*height*4;
        result = fwrite(&header,sizeof(header),1,file)==1 && fwrite(&info.bmiHeader,sizeof(BITMAPINFOHEADER),1,file)==1 &&
            fwrite(pixels,width*height*4,1,file)==1 ? 0 : 1;
        fclose(file);
    }
    SelectObject(dc,old); DeleteObject(bitmap); DeleteDC(dc); return result;
}
}
int WINAPI wWinMain(HINSTANCE instance,HINSTANCE,LPWSTR,int show) {
    font=CreateFontW(-16,0,0,0,FW_NORMAL,FALSE,FALSE,FALSE,DEFAULT_CHARSET,OUT_DEFAULT_PRECIS,CLIP_DEFAULT_PRECIS,CLEARTYPE_QUALITY,DEFAULT_PITCH,L"Segoe UI");
    titleFont=CreateFontW(-24,0,0,0,FW_SEMIBOLD,FALSE,FALSE,FALSE,DEFAULT_CHARSET,OUT_DEFAULT_PRECIS,CLIP_DEFAULT_PRECIS,CLEARTYPE_QUALITY,DEFAULT_PITCH,L"Segoe UI");
    int argc=0; wchar_t** args=CommandLineToArgvW(GetCommandLineW(),&argc); int result=0;
    if(argc>=4 && !wcscmp(args[1],L"--render")) {
        if(!load(args[2])) result=1;
        else {
            if(argc>=5) { index=static_cast<uint32_t>(_wtoi(args[4])); if(!reader.read(index,current)) result=1; }
            if(!result) result=render(args[3]);
        }
    } else {
        const bool selfTest=argc>=3 && !wcscmp(args[1],L"--self-test");
        if(argc>=2 && !load(args[selfTest?2:1])) { LocalFree(args); return 1; }
        INITCOMMONCONTROLSEX controls{sizeof(controls),ICC_BAR_CLASSES}; InitCommonControlsEx(&controls);
        WNDCLASSW type{}; type.hInstance=instance; type.lpfnWndProc=procedure; type.lpszClassName=L"AkvrInputPoseViewer";
        type.hCursor=LoadCursor(nullptr,IDC_ARROW); RegisterClassW(&type);
        HWND window=CreateWindowW(type.lpszClassName,L"AKVR Input Lab",WS_OVERLAPPEDWINDOW|WS_CLIPCHILDREN,CW_USEDEFAULT,CW_USEDEFAULT,1280,960,nullptr,nullptr,instance,nullptr);
        if(!window) result=1;
        else if(selfTest) {
            Pose yaw{}; yaw.q[1]=std::sqrt(.5f); yaw.q[3]=std::sqrt(.5f);
            const auto direction=rotate(yaw,{0,0,-1});
            if(std::fabs(direction.x+1)>1e-5f || std::fabs(direction.z)>1e-5f) result=1;
            yaw.active=1; yaw.flags=XR_SPACE_LOCATION_ORIENTATION_VALID_BIT;
            if(drawable(yaw)) result=1; // orientation alone must never invent a position
            if(reader.count()<100) result=1;
            SendMessageW(window,WM_KEYDOWN,VK_RIGHT,0); if(index!=1) result=1;
            SendMessageW(window,WM_KEYDOWN,VK_LEFT,0); if(index!=0) result=1;
            SendMessageW(window,WM_KEYDOWN,'V',0); if(viewMode!=1) result=1;
            SendMessageW(window,WM_KEYDOWN,VK_SPACE,0); if(!playing) result=1;
            playTick-=1000; SendMessageW(window,WM_TIMER,1,0); if(index<2) result=1;
            SendMessageW(window,WM_KEYDOWN,VK_SPACE,0); if(playing) result=1;
            const auto target=std::min(1234u,reader.count()-1);
            SendMessageW(slider,TBM_SETPOS,TRUE,target); SendMessageW(window,WM_HSCROLL,TB_ENDTRACK,0);
            if(index!=target) result=1;
            DestroyWindow(window);
        } else { ShowWindow(window,show); MSG message{}; while(GetMessageW(&message,nullptr,0,0)>0) { TranslateMessage(&message); DispatchMessageW(&message); } }
    }
    LocalFree(args); DeleteObject(font); DeleteObject(titleFont); return result;
}
