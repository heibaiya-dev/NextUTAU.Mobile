// 仅供 Android 的 Worldline 张力曲线使用。独立实现自然三次样条，
// 保留 effects.cpp 使用的构造和求值接口，不依赖外部样条库。
#pragma once

#include <algorithm>
#include <cstddef>
#include <vector>

namespace tk {
class spline {
 public:
  // 上游传入严格递增的频率节点及对应的对数增益。
  spline(const std::vector<double>& x, const std::vector<double>& y)
      : x_(x), y_(y), curvature_(x.size(), 0.0) {
    // 两端二阶导数为零。按一阶导数连续条件列三对角方程，逐行消元。
    std::vector<double> upper(x.size(), 0.0);
    for (std::size_t i = 1; i + 1 < x.size(); ++i) {
      const double left = x[i] - x[i - 1];
      const double right = x[i + 1] - x[i];
      const double delta = (y[i + 1] - y[i]) / right - (y[i] - y[i - 1]) / left;
      const double pivot = 2 * (left + right) - left * upper[i - 1];
      upper[i] = right / pivot;
      curvature_[i] = (6 * delta - left * curvature_[i - 1]) / pivot;
    }
    for (std::size_t i = x.size() - 1; i > 1; --i) {
      curvature_[i - 1] -= upper[i - 1] * curvature_[i];
    }
  }

  // 对频谱区间插值；特殊采样率使末端超界时沿切线延伸。
  double operator()(double frequency) const {
    if (frequency <= x_.front()) {
      const double h = x_[1] - x_[0];
      const double slope = (y_[1] - y_[0]) / h - h * curvature_[1] / 6;
      return y_[0] + (frequency - x_[0]) * slope;
    }
    if (frequency >= x_.back()) {
      const std::size_t p = x_.size() - 2;
      const double h = x_.back() - x_[p];
      const double slope = (y_.back() - y_[p]) / h + h * curvature_[p] / 6;
      return y_.back() + (frequency - x_.back()) * slope;
    }
    const auto next = std::upper_bound(x_.begin(), x_.end(), frequency);
    const std::size_t i = static_cast<std::size_t>(next - x_.begin()) - 1;
    const double h = x_[i + 1] - x_[i];
    const double t = (frequency - x_[i]) / h;
    const double u = 1 - t;
    return u * y_[i] + t * y_[i + 1] + h * h / 6 *
           (u * (u * u - 1) * curvature_[i] + t * (t * t - 1) * curvature_[i + 1]);
  }

 private:
  std::vector<double> x_, y_, curvature_;
};
}  // namespace tk
