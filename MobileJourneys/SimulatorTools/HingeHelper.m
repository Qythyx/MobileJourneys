// Adapted from the hinge helper of devicehubctl, https://github.com/ChrisThoma/devicehubctl
//
// MIT License
//
// Copyright (c) 2026 Chris Thoma
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

// Moves the hinge of a simulator that folds, through SpringBoard's display test service, which only a process
// inside the simulator holding the entitlement com.apple.springboard.sbdisplay.service can reach. Run it with
// `xcrun simctl spawn`. A sweep argument's position is degrees / 180, parsed by SpringBoard's own argument parser.
// Device Hub is Xcode's Simulator window, whose fold controls send "pose presses" to SpringBoard.

#import <Foundation/Foundation.h>
#import <dlfcn.h>
typedef struct { long long w[8]; } Swap;     // SBFDisplayToolSwapSettings, 64 bytes
@interface SBSDisplayToolServiceConnection : NSObject
- (void)swapDisplayWithSettings:(Swap)s completionHandler:(void (^)(NSError *))c;
- (void)unlockForTestingWithCompletion:(void (^)(void))c;  // its reply isn't an object
@end
static NSError *await(void (^call)(void (^)(NSError *))) {
  __block NSError *result = nil;
  dispatch_semaphore_t done = dispatch_semaphore_create(0);
  call(^(NSError *e) { result = e; dispatch_semaphore_signal(done); });
  if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 300 * NSEC_PER_SEC)))
    return [NSError errorWithDomain:@"hinge-helper" code:1 userInfo:@{NSLocalizedDescriptionKey: @"SpringBoard didn't answer"}];
  return result;
}
int main(int argc, char **argv) { @autoreleasepool {
  dlopen("/System/Library/PrivateFrameworks/SpringBoardServices.framework/SpringBoardServices", RTLD_NOW);
  void *foundation = dlopen("/System/Library/PrivateFrameworks/SpringBoardFoundation.framework/SpringBoardFoundation", RTLD_NOW);
  BOOL (*parseSwap)(NSArray *, Swap *, NSError **) = dlsym(foundation, "SBFDisplayToolSwapSettingsFromArguments");
  Class connection = NSClassFromString(@"SBSDisplayToolServiceConnection");
  if (!parseSwap || !connection || argc < 3) { fprintf(stderr, "This simulator runtime has no hinge test service.\n"); return 3; }
  if (strcmp(argv[1], "sweep")) { fprintf(stderr, "usage: hinge-helper sweep <degrees>:<seconds>[:<hold>[:fade|continuous]] ...\n"); return 2; }
  SBSDisplayToolServiceConnection *c = [connection new];
  for (int i = 2; i < argc; i++) {
    NSArray *p = [@(argv[i]) componentsSeparatedByString:@":"];
    double degrees = [p[0] doubleValue], seconds = p.count > 1 ? [p[1] doubleValue] : 2, hold = p.count > 2 ? [p[2] doubleValue] : 0;
    NSMutableArray *args = [@[[NSString stringWithFormat:@"-position=%.6f", degrees / 180], [NSString stringWithFormat:@"-duration=%g", seconds], @"-wait"] mutableCopy];
    if (p.count > 3 && [p[3] length]) [args addObject:[@"-" stringByAppendingString:p[3]]];
    Swap s = {0}; NSError *e = nil;
    if (!parseSwap(args, &s, &e)) { fprintf(stderr, "%s\n", e.localizedDescription.UTF8String); return 2; }
    NSDate *start = [NSDate date];
    // Right after a pose press SpringBoard can still be finishing that swap.
    for (int tries = 0; tries < 20; tries++) {
      e = await(^(void (^r)(NSError *)) { [c swapDisplayWithSettings:s completionHandler:r]; });
      if (!e || ![e.localizedDescription containsString:@"in flight"]) break;
      usleep(500000);
    }
    if (e) { fprintf(stderr, "%s: %s\n", argv[i], e.localizedDescription.UTF8String); return 1; }
    printf("%s took %.2f s\n", argv[i], -start.timeIntervalSinceNow); fflush(stdout);
    if (hold > 0) usleep(hold * 1e6);
  }
  // The lock outlives a sweep by up to 10 s and SpringBoard drops Device Hub's
  // pose presses while it's held. The angle stays where it is without it.
  dispatch_semaphore_t unlocked = dispatch_semaphore_create(0);
  [c unlockForTestingWithCompletion:^{ dispatch_semaphore_signal(unlocked); }];
  dispatch_semaphore_wait(unlocked, dispatch_time(DISPATCH_TIME_NOW, 2 * NSEC_PER_SEC));
  return 0;
} }
