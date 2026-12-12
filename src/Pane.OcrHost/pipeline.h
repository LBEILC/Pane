#pragma once
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <sstream>
#include <string>
#include <vector>
#define ORT_API_MANUAL_INIT
#include <onnxruntime_cxx_api.h>

namespace ocr {
namespace fs = std::filesystem;
struct Point { double x, y; };
struct Image { int width, height; std::vector<uint8_t> pixels; };
// 仿射坐标系保存检测块和行裁切至输入图的逆映射。
struct Patch {
    Point origin, horizontal, vertical;
    Point at(double x, double y) const {
        return {origin.x+x*horizontal.x+y*vertical.x, origin.y+x*horizontal.y+y*vertical.y};
    }
};
struct Line { std::string text; int left, top, right, bottom; float score; };
struct Box { Patch patch; int left, top, right, bottom; };

inline std::vector<float> sample(const Image& image, const Patch& patch, int height, int width, int content) {
    std::vector<float> tensor(3*width*height);
    for (int y=0; y<height; ++y) for (int x=0; x<content; ++x) {
        Point p=patch.at((x+.5)/content,(y+.5)/height);
        double sx=std::clamp(p.x-.5,0.,double(image.width-1)), sy=std::clamp(p.y-.5,0.,double(image.height-1));
        int x0=int(sx), x1=std::min(x0+1,image.width-1), y0=int(sy), y1=std::min(y0+1,image.height-1);
        for (int c=0; c<3; ++c) {
            auto pixel=[&](int row,int col){ return image.pixels[4*(row*image.width+col)+c]; };
            double upper=std::lerp(pixel(y0,x0),pixel(y0,x1),sx-x0);
            double lower=std::lerp(pixel(y1,x0),pixel(y1,x1),sx-x0);
            tensor[(c*height+y)*width+x]=float(std::lerp(upper,lower,sy-y0)/127.5-1);
        }
    }
    return tensor;
}

struct Model {
    Ort::Session session;
    Ort::AllocatorWithDefaultOptions allocator;
    Ort::AllocatedStringPtr input, output;
    Model(Ort::Env& env, const fs::path& path, Ort::SessionOptions& options):
        session(env,path.c_str(),options),input(session.GetInputNameAllocated(0,allocator)),
        output(session.GetOutputNameAllocated(0,allocator)) {}
    Ort::Value run(const Image& image,const Patch& patch,int height,int width,int content) {
        auto data=sample(image,patch,height,width,content);
        int64_t shape[]{1,3,height,width};
        auto memory=Ort::MemoryInfo::CreateCpu(OrtArenaAllocator,OrtMemTypeDefault);
        auto tensor=Ort::Value::CreateTensor<float>(memory,data.data(),data.size(),shape,4);
        const char* in=input.get(); const char* out=output.get();
        auto result=session.Run(Ort::RunOptions{nullptr},&in,&tensor,1,&out,1);
        return std::move(result.front());
    }
};

inline bool overlap(const Box& a,const Box& b) {
    double intersection=std::max(0,std::min(a.right,b.right)-std::max(a.left,b.left))*
                        std::max(0,std::min(a.bottom,b.bottom)-std::max(a.top,b.top));
    double smallerArea=std::min((a.right-a.left)*(a.bottom-a.top),(b.right-b.left)*(b.bottom-b.top));
    return smallerArea>0 && intersection/smallerArea>.72;
}

class Pipeline {
    Model det,cls,rec;
    std::vector<std::string> alphabet{""};

    void detect(const Image& image,int left,int top,int w,int h,std::vector<Box>& boxes) {
        // 纯色分块无文字，避免对大幅留白反复建张量。
        auto first=image.pixels.data()+4*(top*image.width+left);
        bool uniform=true;
        for(int y=top;y<top+h && uniform;++y) for(int x=left;x<left+w;++x) {
            auto p=image.pixels.data()+4*(y*image.width+x);
            if(p[0]!=first[0] || p[1]!=first[1] || p[2]!=first[2]) {uniform=false;break;}
        }
        if(uniform) return;
        double scale=std::min(1.5,1280./std::max(w,h));
        int dw=std::max(32,int(std::round(w*scale/32))*32),dh=std::max(32,int(std::round(h*scale/32))*32);
        Patch tile{{double(left),double(top)},{double(w),0},{0,double(h)}};
        auto output=det.run(image,tile,dh,dw,dw);
        auto dims=output.GetTensorTypeAndShapeInfo().GetShape();
        if(dims!=std::vector<int64_t>{1,1,dh,dw}) throw std::runtime_error("det");
        auto prob=output.GetTensorData<float>();
        std::vector<uint8_t> mask(dw*dh);
        for(int i=0;i<dw*dh;++i) mask[i]=prob[i]>.30f;
        std::vector<int> component;
        for(int i=0;i<dw*dh;++i) {
            if(!mask[i]) continue;
            component.clear(); component.push_back(i); mask[i]=0;
            double sx=0,sy=0,sxx=0,syy=0,sxy=0,score=0;
            for(size_t j=0;j<component.size();++j) {
                int pos=component[j],x=pos%dw,y=pos/dw;
                sx+=x;sy+=y;sxx+=x*x;syy+=y*y;sxy+=x*y;score+=prob[pos];
                for(int yy=std::max(0,y-1);yy<=std::min(dh-1,y+1);++yy)
                    for(int xx=std::max(0,x-1);xx<=std::min(dw-1,x+1);++xx) {
                        int k=yy*dw+xx;
                        if(mask[k]) {mask[k]=0;component.push_back(k);}
                    }
            }
            double n=double(component.size());
            if(n<9 || score/n<.5) continue;
            double angle=.5*std::atan2(2*(sxy-sx*sy/n),sxx-sx*sx/n-syy+sy*sy/n);
            double c=std::cos(angle),s=std::sin(angle);
            double u0=1e9,v0=1e9,u1=-1e9,v1=-1e9;
            for(int pos:component) {
                double x=pos%dw+.5,y=pos/dw+.5,u=x*c+y*s,v=y*c-x*s;
                u0=std::min(u0,u);u1=std::max(u1,u);v0=std::min(v0,v);v1=std::max(v1,v);
            }
            if(std::min(u1-u0,v1-v0)<2) continue;
            double expand=1.6*(u1-u0)*(v1-v0)/(2*(u1-u0+v1-v0));
            u0-=expand;u1+=expand;v0-=expand;v1+=expand;
            Patch region{{left+(u0*c-v0*s)*w/dw,top+(u0*s+v0*c)*h/dh},
                         {(u1-u0)*c*w/dw,(u1-u0)*s*h/dh},{-(v1-v0)*s*w/dw,(v1-v0)*c*h/dh}};
            Box box{region,image.width,image.height,0,0};
            for(int yy:{0,1}) for(int xx:{0,1}) {
                Point p=region.at(xx,yy);
                box.left=std::min(box.left,std::clamp(int(std::floor(p.x)),0,image.width));
                box.right=std::max(box.right,std::clamp(int(std::ceil(p.x)),0,image.width));
                box.top=std::min(box.top,std::clamp(int(std::floor(p.y)),0,image.height));
                box.bottom=std::max(box.bottom,std::clamp(int(std::ceil(p.y)),0,image.height));
            }
            if(boxes.size()>=2048) throw std::runtime_error("boxes");
            boxes.push_back(box);
        }
    }
public:
    Pipeline(Ort::Env& env,const fs::path& models,Ort::SessionOptions& options):
        det(env,models/L"PP-OCRv6_det_small.onnx",options),cls(env,models/L"ch_ppocr_mobile_v2.0_cls_mobile.onnx",options),
        rec(env,models/L"PP-OCRv6_rec_small.onnx",options) {
        auto meta=rec.session.GetModelMetadata().LookupCustomMetadataMapAllocated("character",rec.allocator);
        if(!meta) throw std::runtime_error("dictionary");
        std::istringstream stream(meta.get());
        for(std::string entry;std::getline(stream,entry);) alphabet.push_back(entry);
        alphabet.emplace_back(" ");
    }
    std::vector<Line> read(const Image& image) {
        std::vector<Box> boxes;
        detect(image,0,0,image.width,image.height,boxes);
        if(std::max(image.width,image.height)>1536) {
            for(int y=0;y<image.height;y+=896) for(int x=0;x<image.width;x+=1152)
                detect(image,x,y,std::min(1280,image.width-x),std::min(1024,image.height-y),boxes);
        }
        auto area=[](const Box& b){return (b.right-b.left)*(b.bottom-b.top);};
        std::stable_sort(boxes.begin(),boxes.end(),[&](auto& a,auto& b){return area(a)>area(b);});
        std::vector<Box> kept;
        for(auto& b:boxes) if(std::none_of(kept.begin(),kept.end(),[&](auto& k){return overlap(b,k);})) kept.push_back(b);
        std::stable_sort(kept.begin(),kept.end(),[](auto& a,auto& b){return a.top<b.top;});
        std::vector<Line> lines;
        for(size_t row=0;row<kept.size();) {
            size_t end=row+1;
            int tolerance=std::max(2,(kept[row].bottom-kept[row].top)/2);
            while(end<kept.size() && kept[end].top-kept[row].top<tolerance) ++end;
            std::sort(kept.begin()+row,kept.begin()+end,[](auto& a,auto& b){return a.left<b.left;});
            row=end;
        }
        for(const auto& b:kept) {
            auto patch=b.patch;
            int needed=std::clamp(int(std::ceil(48*std::hypot(patch.horizontal.x,patch.horizontal.y)/
                                                    std::hypot(patch.vertical.x,patch.vertical.y))),1,2048);
            auto orientation=cls.run(image,patch,48,192,std::min(needed,192));
            if(orientation.GetTensorTypeAndShapeInfo().GetElementCount()!=2) throw std::runtime_error("cls");
            if(orientation.GetTensorData<float>()[1]>.9) {
                patch.origin=patch.at(1,1);
                patch.horizontal={-patch.horizontal.x,-patch.horizontal.y};
                patch.vertical={-patch.vertical.x,-patch.vertical.y};
            }
            auto result=rec.run(image,patch,48,std::max(320,needed),needed);
            auto dims=result.GetTensorTypeAndShapeInfo().GetShape();
            if(dims.size()!=3 || dims[0]!=1 || dims[2]!=int64_t(alphabet.size())) throw std::runtime_error("rec");
            auto values=result.GetTensorData<float>();
            Line line{"",b.left,b.top,b.right,b.bottom,0};
            int previous=-1,count=0;
            for(int t=0;t<dims[1];++t) {
                auto scores=values+t*dims[2]; int index=int(std::max_element(scores,scores+dims[2])-scores);
                if(index && index!=previous) {line.text+=alphabet[index];line.score+=scores[index];++count;}
                previous=index;
            }
            if(count && (line.score/=count)>=.50f) lines.push_back(std::move(line));
        }
        return lines;
    }
};
}
